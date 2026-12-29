using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Dataisland.LLM.Providers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Polly;
using Polly.CircuitBreaker;

namespace Dataisland.LLM;

public class LlmService : ILlmService
{
    private readonly LlmOptions _options;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ILlmProvider> _providers = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ResiliencePipeline> _circuitBreakers = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedPrefix> _cachePrefixes = new();
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<LlmService> _logger;
    private readonly LlmPricingRegistry _pricingRegistry;

    public LlmService(LlmOptions options, ILoggerFactory loggerFactory)
    {
        _options = options;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<LlmService>();
        _pricingRegistry = new LlmPricingRegistry();
    }

    /// <summary>
    /// Circuit breaker per provider and model — and per API key when <see cref="LlmOptions.IsolateByApiKey"/> is on — so that
    /// a failing Normal tier does not block the Backup tier.
    /// </summary>
    private ResiliencePipeline GetCircuitBreaker(ModelConfig config)
    {
        var key = $"{config.Provider}:{config.Model}{KeySuffix(config)}";
        return _circuitBreakers.GetOrAdd(key, _ => new ResiliencePipelineBuilder()
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                // Content refusals depend on the request, not provider availability.
                ShouldHandle = args => ValueTask.FromResult(args.Outcome.Exception is not null
                    and not OperationCanceledException and not LlmContentBlockedException),
                FailureRatio = 0.5,
                SamplingDuration = TimeSpan.FromSeconds(30),
                MinimumThroughput = 5,
                BreakDuration = TimeSpan.FromSeconds(60),
                OnOpened = args =>
                {
                    _logger.LogWarning("LLM circuit breaker OPENED for {Model} ({Duration}s)",
                        config.Model, args.BreakDuration.TotalSeconds);
                    return ValueTask.CompletedTask;
                },
                OnClosed = _ =>
                {
                    _logger.LogInformation("LLM circuit breaker CLOSED for {Model}", config.Model);
                    return ValueTask.CompletedTask;
                },
                OnHalfOpened = _ =>
                {
                    _logger.LogInformation("LLM circuit breaker HALF-OPEN for {Model}", config.Model);
                    return ValueTask.CompletedTask;
                }
            })
            .Build());
    }

    public async Task<string?> CreateContextCacheAsync(ModelTier tier, string? systemInstruction,
        IReadOnlyList<LlmMessage> contents, TimeSpan ttl, CancellationToken ct = default)
    {
        var config = GetConfig(tier);
        var name = await GetOrCreateProvider(config).CreateContextCacheAsync(systemInstruction, contents, ttl, ct);
        if (name is not null)
        {
            var now = DateTime.UtcNow;
            foreach (var expired in _cachePrefixes.Where(p => p.Value.ExpiresAtUtc <= now).Select(p => p.Key).ToList())
                _cachePrefixes.TryRemove(expired, out _);
            _cachePrefixes[name] = new CachedPrefix(systemInstruction, contents.ToArray(), now + ttl);
        }
        return name;
    }

    public Task DeleteContextCacheAsync(ModelTier tier, string cacheName, CancellationToken ct = default)
    {
        _cachePrefixes.TryRemove(cacheName, out _);
        var config = GetConfig(tier);
        return GetOrCreateProvider(config).DeleteContextCacheAsync(cacheName, ct);
    }

    private sealed record CachedPrefix(string? SystemInstruction, IReadOnlyList<LlmMessage> Contents, DateTime ExpiresAtUtc);

    // A context cache belongs to one model, so a Backup fallback (another model) cannot read it — and the
    // caller left the cached prefix out of its messages on purpose. Without putting that prefix back inline,
    // the fallback answers a prompt that says "(provided in the shared clinical context above)" with nothing
    // above it: the patient data and the doctor's prescriptions are simply absent (re-audit R01).
    private (IReadOnlyList<LlmMessage> Messages, string? SystemPrompt) WithCachedPrefixInline(
        IReadOnlyList<LlmMessage> messages, string? systemPrompt, string? cachedContentName)
    {
        if (string.IsNullOrWhiteSpace(cachedContentName))
            return (messages, systemPrompt);

        if (!_cachePrefixes.TryGetValue(cachedContentName, out var prefix))
        {
            _logger.LogWarning(
                "Falling back from context cache {Cache}, whose content this process does not hold — the fallback call goes without the shared prefix",
                cachedContentName);
            return (messages, systemPrompt);
        }

        var system = string.IsNullOrWhiteSpace(prefix.SystemInstruction) ? systemPrompt
            : string.IsNullOrWhiteSpace(systemPrompt) ? prefix.SystemInstruction
            : prefix.SystemInstruction + "\n\n" + systemPrompt;

        // Same order the cached call had: cached prefix first, then the per-call turn. Adjacent user turns are
        // joined so providers that expect alternating roles receive one user turn.
        var merged = new List<LlmMessage>(prefix.Contents.Count + messages.Count);
        merged.AddRange(prefix.Contents);
        var rest = messages.AsEnumerable();
        if (merged.Count > 0 && messages.Count > 0
            && merged[^1].Role == "user" && messages[0].Role == "user"
            && merged[^1].Images is null && messages[0].Images is null)
        {
            merged[^1] = merged[^1] with { Content = merged[^1].Content + "\n\n" + messages[0].Content };
            rest = messages.Skip(1);
        }
        merged.AddRange(rest);
        return (merged, system);
    }

    public async Task<LlmResponse> CompleteAsync(
        ModelTier tier, IReadOnlyList<LlmMessage> messages,
        string? systemPrompt = null, float? temperature = null, int? maxTokens = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default,
        string? cachedContentName = null)
    {
        var journal = new LlmAttemptJournal();
        try
        {
            return await CompleteAsyncCore(tier, messages, systemPrompt, temperature, maxTokens,
                timeout, ct, cachedContentName, journal);
        }
        catch (Exception ex)
        {
            LlmAttemptJournalException.Attach(ex, journal.Snapshot());
            throw;
        }
    }

    private async Task<LlmResponse> CompleteAsyncCore(
        ModelTier tier, IReadOnlyList<LlmMessage> messages,
        string? systemPrompt, float? temperature, int? maxTokens,
        TimeSpan? timeout,
        CancellationToken ct,
        string? cachedContentName,
        LlmAttemptJournal journal,
        ModelConfig? fellBackFrom = null,
        ModelConfig? configOverride = null)
    {
        var config = configOverride ?? GetConfig(tier);
        var provider = GetOrCreateProvider(config);
        var (fallbackMessages, fallbackSystemPrompt) = WithCachedPrefixInline(messages, systemPrompt, cachedContentName);

        var request = new LlmRequest(
            Model: config.Model,
            Messages: messages,
            Temperature: temperature ?? config.Temperature,
            MaxTokens: maxTokens ?? config.MaxTokens,
            SystemPrompt: systemPrompt
        )
        {
            CachedContentName = cachedContentName
        };

        var tierName = tier.ToString();
        var effectiveTimeoutSeconds = timeout?.TotalSeconds > 0 ? timeout.Value.TotalSeconds : config.TimeoutSeconds;
        var sw = Stopwatch.StartNew();

        // Retry with backoff on the PRIMARY tier first, then fall back to Backup.
        // Tight budget: one retry on primary (2 attempts total), no retries on backup.
        // Each retry re-sends the full prompt — the old {5,15,30} schedule meant one flaky call
        // could bill up to 8 prompts before giving up. A single retry catches transient blips
        // (quota, brief 5xx) while preventing runaway cost when a model is truly unhappy.
        var retryDelays = tier == ModelTier.Backup ? Array.Empty<int>() : new[] { 5 };

        for (var attempt = 0; attempt <= retryDelays.Length; attempt++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSeconds));

                var response = await ExecuteAttemptAsync(
                    config, tier, provider, request, timeoutCts.Token, journal);

                sw.Stop();
                RecordMetrics(config, tierName, response, sw.Elapsed);

                if (attempt > 0)
                    _logger.LogInformation("LLM call succeeded for tier {Tier} on retry attempt {Attempt}", tier, attempt);

                return response with { Attempts = journal.Snapshot() };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller (MassTransit consumer, pod shutdown, KEDA scale-down) asked us to stop.
                // Do NOT retry and do NOT fall back to Backup — that just burns more prompts on
                // work the caller already abandoned. Rethrow immediately; the case will be
                // redelivered by MassTransit on the next consumer if applicable.
                throw;
            }
            catch (BrokenCircuitException ex) when (tier != ModelTier.Backup)
            {
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "circuit_open").Inc();
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning("LLM circuit breaker is open for tier {Tier}, falling back to Backup", tier);
                return await CompleteAsyncCore(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                    temperature, maxTokens, timeout, ct, null, journal);
            }
            catch (LlmContentBlockedException ex) when (tier != ModelTier.Backup)
            {
                // Safety/content-filter block on primary — retrying the same model will reproduce the
                // block. Jump straight to Backup (typically a different provider).
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "content_blocked").Inc();
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning(ex, "LLM content blocked on tier {Tier}, skipping retries and falling back to Backup", tier);
                return await CompleteAsyncCore(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                    temperature, maxTokens, timeout, ct, null, journal, config);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "timeout").Inc();
                LlmMetrics.RequestDurationSeconds.WithLabels(config.Model, tierName, config.Provider).Observe(sw.Elapsed.TotalSeconds);
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning("LLM call timed out after {Timeout}s for tier {Tier} (attempt {Attempt})",
                        effectiveTimeoutSeconds, tier, attempt + 1);

                // Timeout — no point retrying, go to backup
                if (tier != ModelTier.Backup)
                    return await CompleteAsyncCore(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                        temperature, maxTokens, timeout, ct, null, journal, config);
                throw new TimeoutException($"LLM call timed out after {effectiveTimeoutSeconds}s (model: {config.Model})");
            }
            catch (Exception ex) when (tier == ModelTier.Backup && (ex is BrokenCircuitException || KeyFailure(ex) is not null)
                && BackupOnPrimaryKey(config, fellBackFrom) is not null)
            {
                // The primary did not fail on its key (a refused or unparseable answer, a timeout), and the Backup's own key
                // cannot answer. Ask the Backup model on the primary's key — the call this fallback always made before the
                // keys were isolated — instead of failing the case over a second key nobody is watching.
                var status = KeyFailure(ex) ?? "circuit_open";
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, status).Inc();
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning("Backup key unavailable ({Status}) for tier {Tier}, using the primary's key", status, tier);
                return await CompleteAsyncCore(ModelTier.Backup, messages, systemPrompt,
                    temperature, maxTokens, timeout, ct, null, journal, null, BackupOnPrimaryKey(config, fellBackFrom));
            }
            catch (Exception ex) when (KeyFailure(ex) is not null)
            {
                var status = KeyFailure(ex)!;
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, status).Inc();
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning(ex, "LLM key unavailable ({Status}) on tier {Tier}", status, tier);
                // The last tier: reported as an open circuit, so callers keep treating "no tier can answer" as transient —
                // what they received before, when the Backup shared the primary's breaker — now with the reason in it.
                if (tier == ModelTier.Backup)
                    throw ex as BrokenCircuitException ?? new BrokenCircuitException($"LLM key unavailable ({status})", ex);
                return await CompleteAsyncCore(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                    temperature, maxTokens, timeout, ct, null, journal);
            }
            catch (Exception ex) when (attempt < retryDelays.Length)
            {
                // Retryable error (rate limit, server error) — wait and retry on SAME tier
                var delay = retryDelays[attempt];
                var category = ClassifyTransientError(ex);
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning(ex, "LLM call failed ({Category}) for tier {Tier} (attempt {Attempt}/{Max}), retrying in {Delay}s",
                        category, tier, attempt + 1, retryDelays.Length + 1, delay);
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, category).Inc();

                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                sw = Stopwatch.StartNew(); // reset timer for next attempt
            }
            catch (Exception ex) when (tier != ModelTier.Backup)
            {
                // All retries exhausted — fall back to Backup tier
                sw.Stop();
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "error").Inc();
                LlmMetrics.RequestDurationSeconds.WithLabels(config.Model, tierName, config.Provider).Observe(sw.Elapsed.TotalSeconds);

                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning(ex, "LLM call failed for tier {Tier} after {Attempts} attempts, falling back to Backup",
                        tier, retryDelays.Length + 1);
                return await CompleteAsyncCore(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                    temperature, maxTokens, timeout, ct, null, journal, config);
            }
        }

        // Should not reach here, but satisfy compiler
        throw new InvalidOperationException("LLM retry loop exited unexpectedly");
    }

    public async Task<LlmResponse<T>> CompleteAsync<T>(
        ModelTier tier, IReadOnlyList<LlmMessage> messages,
        string? systemPrompt = null, float? temperature = null, int? maxTokens = null,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string[]>? propertyEnums = null,
        CancellationToken ct = default,
        string? cachedContentName = null) where T : class
    {
        var journal = new LlmAttemptJournal();
        try
        {
            return await CompleteAsyncCore<T>(tier, messages, systemPrompt, temperature, maxTokens,
                timeout, propertyEnums, ct, cachedContentName, journal);
        }
        catch (Exception ex)
        {
            LlmAttemptJournalException.Attach(ex, journal.Snapshot());
            throw;
        }
    }

    private async Task<LlmResponse<T>> CompleteAsyncCore<T>(
        ModelTier tier, IReadOnlyList<LlmMessage> messages,
        string? systemPrompt, float? temperature, int? maxTokens,
        TimeSpan? timeout,
        IReadOnlyDictionary<string, string[]>? propertyEnums,
        CancellationToken ct,
        string? cachedContentName,
        LlmAttemptJournal journal,
        ModelConfig? fellBackFrom = null,
        ModelConfig? configOverride = null) where T : class
    {
        var config = configOverride ?? GetConfig(tier);
        var supportsJsonSchema = SupportsJsonSchema(config);
        var baseSchema = JsonSchemaGenerator.Generate<T>();
        // Per-request tightening (e.g. Phase C's candidate file IDs). We don't touch the
        // module-level schema cache — ApplyPropertyEnums returns a fresh string.
        var schema = propertyEnums is { Count: > 0 }
            ? JsonSchemaGenerator.ApplyPropertyEnums(baseSchema, propertyEnums)
            : baseSchema;
        var typeName = typeof(T).Name;
        var effectiveTimeoutSeconds = timeout?.TotalSeconds > 0 ? timeout.Value.TotalSeconds : config.TimeoutSeconds;
        var (fallbackMessages, fallbackSystemPrompt) = WithCachedPrefixInline(messages, systemPrompt, cachedContentName);

        // Enhance system prompt with JSON instruction
        var enhancedSystemPrompt = systemPrompt ?? "";
        if (!supportsJsonSchema)
        {
            // For providers without native schema support, instruct via prompt
            enhancedSystemPrompt += $"\n\nYou MUST respond with valid JSON matching this schema:\n{schema}\nDo NOT include any text outside the JSON object.";
        }

        var provider = GetOrCreateProvider(config);
        var request = new LlmRequest(
            Model: config.Model,
            Messages: messages,
            Temperature: temperature ?? config.Temperature,
            MaxTokens: maxTokens ?? config.MaxTokens,
            // When cached, the system instruction lives in the cache — drop the per-request one
            // (Gemini rejects both together). Schema/response-format stay per-request.
            SystemPrompt: string.IsNullOrWhiteSpace(cachedContentName) ? enhancedSystemPrompt : null
        )
        {
            ResponseFormat = supportsJsonSchema ? LlmResponseFormat.JsonSchema : LlmResponseFormat.Json,
            JsonSchema = schema,
            JsonSchemaName = typeName,
            CachedContentName = cachedContentName
        };

        var tierName = tier.ToString();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // See note on the non-generic overload: tight retry budget (1 retry on primary, none on
        // backup) so a flaky call can't multiply prompt cost by 8×.
        var retryDelays = tier == ModelTier.Backup ? Array.Empty<int>() : new[] { 5 };

        for (var attempt = 0; attempt <= retryDelays.Length; attempt++)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSeconds));

                var response = await ExecuteAttemptAsync(
                    config, tier, provider, request, timeoutCts.Token, journal);

                sw.Stop();
                RecordMetrics(config, tierName, response, sw.Elapsed);

                var parsed = JsonResponseParser.TryParse<T>(response.Content,
                    response.IsTruncated ? NullLogger.Instance : _logger);

                // A null parse means the LLM returned malformed/empty JSON. Previously we
                // retried on the same tier with the same prompt before falling back to Backup
                // — but the retry has the SAME schema on the SAME model, so if the model
                // produced garbage once it usually produces garbage again. We pay for two
                // billed calls to get the same failure.
                //
                // Skip the same-tier retry and go straight to Backup. This trades a ~9K-token
                // Normal call for a Backup call (different model, different chance of success).
                // Net: 1 billed call saved per parse-failure event.
                if (parsed is null && tier != ModelTier.Backup)
                {
                    // Runaway repetition: the model got stuck emitting a long run of one character
                    // (e.g. thousands of tabs in a field), blew MaxTokens and truncated the JSON. This
                    // is a sampling artefact, not deterministic garbage — but at temperature 0 a plain
                    // re-sample reproduces it, so retry the SAME tier once with a raised temperature to
                    // break the loop before spending a Backup call. Containing the failure to THIS call
                    // is what stops the whole case from failing → being redelivered → reprocessed 3-9×
                    // (the observed Dobrobut overpay spike). Non-degenerate garbage still skips the
                    // same-tier retry (a re-sample wouldn't help) and goes straight to Backup as before.
                    var degenerate = IsDegenerateResponse(response.Content);
                    if (degenerate && attempt < retryDelays.Length)
                    {
                        LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "retry").Inc();
                        if (!response.IsTruncated)
                            _logger.LogWarning(
                                "Degenerate/looping response for tier {Tier}<{Type}> (len={Len}) — same-tier retry with raised temperature to break the loop",
                                tier, typeName, response.Content.Length);
                        request = request with { Temperature = Math.Max(0.5f, request.Temperature + 0.4f) };
                        continue;
                    }

                    if (!response.IsTruncated)
                        _logger.LogWarning(
                            "LLM returned unparseable JSON for tier {Tier}<{Type}> — falling straight to Backup. Raw: {Raw}",
                            tier, typeName,
                            response.Content.Length > 200 ? response.Content[..200] + "..." : response.Content);
                    LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "parse_fallback").Inc();
                    // On a degenerate loop, raise the Backup temperature too so it doesn't reproduce
                    // the same deterministic repetition.
                    var backupTemperature = degenerate
                        ? Math.Max(0.5f, (temperature ?? config.Temperature) + 0.4f)
                        : temperature;
                    return await CompleteAsyncCore<T>(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                        backupTemperature, maxTokens, timeout, propertyEnums, ct, null, journal, config);
                }

                if (attempt > 0)
                    _logger.LogInformation("LLM call succeeded for tier {Tier}<{Type}> on retry attempt {Attempt}",
                        tier, typeName, attempt);

                return new LlmResponse<T>(
                    Value: parsed,
                    RawContent: response.Content,
                    PromptTokens: response.PromptTokens,
                    CompletionTokens: response.CompletionTokens,
                    Model: response.Model)
                {
                    Attempts = journal.Snapshot(),
                    CachedTokens = response.CachedTokens,
                    ReasoningTokens = response.ReasoningTokens,
                    IsTruncated = response.IsTruncated
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Caller abandoned the work (MassTransit consumer stopping, pod drain). Don't
                // retry, don't fall back — that just burns more prompts on a cancelled case.
                throw;
            }
            catch (BrokenCircuitException ex) when (tier != ModelTier.Backup)
            {
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "circuit_open").Inc();
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning("LLM circuit breaker is open for tier {Tier}<{Type}>, falling back to Backup", tier, typeName);
                return await CompleteAsyncCore<T>(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                    temperature, maxTokens, timeout, propertyEnums, ct, null, journal);
            }
            catch (LlmContentBlockedException ex) when (tier != ModelTier.Backup)
            {
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "content_blocked").Inc();
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning(ex, "LLM content blocked on tier {Tier}<{Type}>, skipping retries and falling back to Backup", tier, typeName);
                return await CompleteAsyncCore<T>(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                    temperature, maxTokens, timeout, propertyEnums, ct, null, journal, config);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "timeout").Inc();
                LlmMetrics.RequestDurationSeconds.WithLabels(config.Model, tierName, config.Provider).Observe(sw.Elapsed.TotalSeconds);
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning("LLM call timed out after {Timeout}s for tier {Tier}<{Type}> (attempt {Attempt})",
                        effectiveTimeoutSeconds, tier, typeName, attempt + 1);

                if (tier != ModelTier.Backup)
                    return await CompleteAsyncCore<T>(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                        temperature, maxTokens, timeout, propertyEnums, ct, null, journal, config);
                throw new TimeoutException($"LLM call timed out after {effectiveTimeoutSeconds}s (model: {config.Model})");
            }
            catch (Exception ex) when (tier == ModelTier.Backup && (ex is BrokenCircuitException || KeyFailure(ex) is not null)
                && BackupOnPrimaryKey(config, fellBackFrom) is not null)
            {
                // The primary did not fail on its key (a refused or unparseable answer, a timeout), and the Backup's own key
                // cannot answer. Ask the Backup model on the primary's key — the call this fallback always made before the
                // keys were isolated — instead of failing the case over a second key nobody is watching.
                var status = KeyFailure(ex) ?? "circuit_open";
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, status).Inc();
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning("Backup key unavailable ({Status}) for tier {Tier}<{Type}>, using the primary's key", status, tier, typeName);
                return await CompleteAsyncCore<T>(ModelTier.Backup, messages, systemPrompt,
                    temperature, maxTokens, timeout, propertyEnums, ct, null, journal, null, BackupOnPrimaryKey(config, fellBackFrom));
            }
            catch (Exception ex) when (KeyFailure(ex) is not null)
            {
                var status = KeyFailure(ex)!;
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, status).Inc();
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning(ex, "LLM key unavailable ({Status}) on tier {Tier}<{Type}>", status, tier, typeName);
                // The last tier: reported as an open circuit, so callers keep treating "no tier can answer" as transient —
                // what they received before, when the Backup shared the primary's breaker — now with the reason in it.
                if (tier == ModelTier.Backup)
                    throw ex as BrokenCircuitException ?? new BrokenCircuitException($"LLM key unavailable ({status})", ex);
                return await CompleteAsyncCore<T>(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                    temperature, maxTokens, timeout, propertyEnums, ct, null, journal);
            }
            catch (Exception ex) when (attempt < retryDelays.Length)
            {
                var delay = retryDelays[attempt];
                var category = ClassifyTransientError(ex);
                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning(ex, "LLM call failed ({Category}) for tier {Tier}<{Type}> (attempt {Attempt}/{Max}), retrying in {Delay}s",
                        category, tier, typeName, attempt + 1, retryDelays.Length + 1, delay);
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, category).Inc();

                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                sw = Stopwatch.StartNew();
            }
            catch (Exception ex) when (tier != ModelTier.Backup)
            {
                sw.Stop();
                LlmMetrics.RequestsTotal.WithLabels(config.Model, tierName, config.Provider, "error").Inc();
                LlmMetrics.RequestDurationSeconds.WithLabels(config.Model, tierName, config.Provider).Observe(sw.Elapsed.TotalSeconds);

                if (!LlmTruncationTelemetry.IsMarkedException(ex))
                    _logger.LogWarning(ex, "LLM call failed for tier {Tier}<{Type}> after {Attempts} attempts, falling back to Backup",
                        tier, typeName, retryDelays.Length + 1);
                return await CompleteAsyncCore<T>(ModelTier.Backup, fallbackMessages, fallbackSystemPrompt,
                    temperature, maxTokens, timeout, propertyEnums, ct, null, journal, config);
            }
        }

        throw new InvalidOperationException("LLM retry loop exited unexpectedly");
    }

    /// <summary>
    /// Label retryable exceptions so rate-limit/quota errors show up distinctly in
    /// metrics — useful when diagnosing whether Gemini quota or generic errors drove a
    /// fallback wave.
    /// </summary>
    /// <summary>A short digest of the key: tells two keys apart without keeping either as a dictionary key.</summary>
    private string KeySuffix(ModelConfig config) =>
        !_options.IsolateByApiKey || string.IsNullOrEmpty(config.ApiKey)
            ? ""
            : ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config.ApiKey)))[..12];

    /// <summary>
    /// The key itself cannot serve any request until a person acts: its project is over the monthly spending cap, or the key
    /// is invalid. Repeating the call on it only buys the same refusal. Null for everything else (and when the switch is off).
    /// </summary>
    private string? KeyFailure(Exception ex)
    {
        if (!_options.IsolateByApiKey) return null;
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e.Message.Contains("spending cap", StringComparison.OrdinalIgnoreCase)) return "spend_cap";
            if (e.Message.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("API key not valid", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("API key expired", StringComparison.OrdinalIgnoreCase))
                return "invalid_key";
        }
        return null;
    }

    /// <summary>
    /// The Backup configuration on the key of the tier that fell back to it — what a fallback used before keys were isolated.
    /// Null when that key cannot serve the Backup (another provider or endpoint) or is the Backup's own key already.
    /// </summary>
    private ModelConfig? BackupOnPrimaryKey(ModelConfig backup, ModelConfig? primary) =>
        _options.IsolateByApiKey && primary is not null
            && string.Equals(primary.Provider, backup.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(primary.BaseUrl, backup.BaseUrl, StringComparison.Ordinal)
            && !string.Equals(primary.ApiKey, backup.ApiKey, StringComparison.Ordinal)
            ? backup.WithApiKey(primary.ApiKey)
            : null;

    private static string ClassifyTransientError(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            var msg = e.Message;
            if (string.IsNullOrEmpty(msg)) continue;
            if (msg.Contains("429", StringComparison.Ordinal)
                || msg.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("quota", StringComparison.OrdinalIgnoreCase))
                return "rate_limit";
            if (msg.Contains("503", StringComparison.Ordinal)
                || msg.Contains("UNAVAILABLE", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("overloaded", StringComparison.OrdinalIgnoreCase))
                return "unavailable";
            if (e.InnerException is null) break;
        }
        return "retry";
    }

    private async Task<LlmResponse> ExecuteAttemptAsync(
        ModelConfig config,
        ModelTier tier,
        ILlmProvider provider,
        LlmRequest request,
        CancellationToken ct,
        LlmAttemptJournal journal)
    {
        var attempt = journal.NextAttempt();
        var phase = LlmPhaseContext.Current;
        var startedAt = DateTimeOffset.UtcNow;
        try
        {
            var response = await GetCircuitBreaker(config).ExecuteAsync(
                async token => await provider.CompleteAsync(request, token), ct);
            var completedAt = DateTimeOffset.UtcNow;
            LlmTruncationTelemetry.RecordResponse(_logger, phase, response.Model, tier, response);
            var estimate = _pricingRegistry.Estimate(
                response.Model,
                response.PromptTokens,
                response.CompletionTokens,
                response.CachedTokens,
                response.ReasoningTokens,
                at: completedAt);
            journal.Append(new LlmAttemptUsage(
                journal.RequestId,
                attempt,
                response.Model,
                tier,
                phase,
                startedAt,
                completedAt,
                response.PromptTokens,
                response.CompletionTokens,
                response.CachedTokens,
                response.ReasoningTokens,
                estimate.Price,
                estimate.TotalUsd,
                "response")
            {
                IsTruncated = response.IsTruncated
            });
            return response;
        }
        catch (Exception ex)
        {
            var completedAt = DateTimeOffset.UtcNow;
            var isTruncated = LlmTruncationTelemetry.RecordException(_logger, phase, config.Model, tier, ex);
            journal.Append(new LlmAttemptUsage(
                journal.RequestId,
                attempt,
                config.Model,
                tier,
                phase,
                startedAt,
                completedAt,
                null,
                null,
                null,
                null,
                _pricingRegistry.GetSnapshot(config.Model, completedAt),
                null,
                ex is OperationCanceledException ? "cancelled" : KeyFailure(ex) ?? ClassifyTransientError(ex))
            {
                IsTruncated = isTruncated
            });
            throw;
        }
    }

    private static bool SupportsJsonSchema(ModelConfig config)
    {
        // OpenAI, Azure, Anthropic via OpenAI-compat endpoints: native structured outputs.
        // Gemini 2.x: supports ResponseJsonSchema (GenerateContentConfig) — the subset of
        // JSON Schema covers every construct JsonSchemaGenerator emits (type, properties,
        // required, additionalProperties, items, enum). Enabling it here avoids the
        // "unparseable JSON" retry loop on Gemini tiers.
        return config.Provider.ToLowerInvariant()
            is "openai" or "azure" or "gpt" or "anthropic"
            or "gemini" or "google";
    }

    public async IAsyncEnumerable<string> CompleteStreamingAsync(
        ModelTier tier, IReadOnlyList<LlmMessage> messages,
        string? systemPrompt = null, float? temperature = null, int? maxTokens = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var config = GetConfig(tier);
        var provider = GetOrCreateProvider(config);

        var request = new LlmRequest(
            Model: config.Model,
            Messages: messages,
            Temperature: temperature ?? config.Temperature,
            MaxTokens: maxTokens ?? config.MaxTokens,
            SystemPrompt: systemPrompt
        );

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));

        await foreach (var token in provider.CompleteStreamingAsync(request, timeoutCts.Token))
        {
            yield return token;
        }
    }

    // Heuristic for a repetition-loop response: the model emitted a long run of one character
    // (whitespace or otherwise), typically hitting MaxTokens and truncating the JSON. A run of
    // >= 40 identical chars is well past anything valid JSON needs (indentation is short) and is
    // the signature of the degenerate loop we retry with a raised temperature.
    private static bool IsDegenerateResponse(string? content)
    {
        if (string.IsNullOrEmpty(content) || content.Length < 200) return false;
        var run = 1;
        for (var i = 1; i < content.Length; i++)
        {
            if (content[i] == content[i - 1])
            {
                if (++run >= 40) return true;
            }
            else
            {
                run = 1;
            }
        }
        return false;
    }

    private void RecordMetrics(ModelConfig config, string tier, LlmResponse response, TimeSpan elapsed)
    {
        var labels = new[] { response.Model, tier, config.Provider };
        var phase = LlmPhaseContext.Current;
        LlmMetrics.PhaseRequestsTotal.WithLabels(phase, response.Model, tier).Inc();

        LlmMetrics.PromptTokensTotal.WithLabels(labels).Inc(response.PromptTokens);
        LlmMetrics.CompletionTokensTotal.WithLabels(labels).Inc(response.CompletionTokens);
        if (response.CachedTokens > 0)
            LlmMetrics.CachedTokensTotal.WithLabels(labels).Inc(response.CachedTokens);
        if (response.ReasoningTokens > 0)
            LlmMetrics.ReasoningTokensTotal.WithLabels(labels).Inc(response.ReasoningTokens);
        LlmMetrics.RequestsTotal.WithLabels(response.Model, tier, config.Provider, "success").Inc();
        LlmMetrics.RequestDurationSeconds.WithLabels(labels).Observe(elapsed.TotalSeconds);

        var estimate = _pricingRegistry.Estimate(
            response.Model,
            response.PromptTokens,
            response.CompletionTokens,
            response.CachedTokens,
            response.ReasoningTokens);
        if (estimate.TotalUsd is { } totalCost)
        {
            var inputCost = estimate.InputUsd.GetValueOrDefault() + estimate.CacheReadUsd.GetValueOrDefault();
            var outputCost = estimate.OutputUsd.GetValueOrDefault();
            var reasoningCost = estimate.ReasoningUsd.GetValueOrDefault();

            LlmMetrics.InputCostDollarsTotal.WithLabels(labels).Inc((double)inputCost);
            LlmMetrics.OutputCostDollarsTotal.WithLabels(labels).Inc((double)outputCost);
            if (reasoningCost > 0)
                LlmMetrics.ReasoningCostDollarsTotal.WithLabels(labels).Inc((double)reasoningCost);
            LlmMetrics.CostDollarsTotal.WithLabels(labels).Inc((double)totalCost);
            LlmMetrics.PhaseCostDollarsTotal.WithLabels(phase, response.Model, tier).Inc((double)totalCost);
        }
        else
        {
            _logger.LogWarning(
                "No effective LLM tariff for model {Model}; cost metrics remain uncertain (status={Status})",
                response.Model,
                estimate.Price.Status);
        }
    }

    private ModelConfig GetConfig(ModelTier tier) => tier switch
    {
        ModelTier.Simple => _options.Simple,
        ModelTier.Normal => _options.Normal,
        ModelTier.Advanced => _options.Advanced,
        ModelTier.Backup => _options.Backup,
        ModelTier.Vision => _options.Vision ?? _options.Normal,
        ModelTier.Light => _options.Light ?? _options.Normal,
        _ => _options.Simple
    };

    public LlmCostEstimate EstimateCostUsd(string model, long promptTokens, long completionTokens,
        long cachedTokens = 0, long reasoningTokens = 0, decimal cacheStorageTokenHours = 0m,
        DateTimeOffset? at = null) =>
        _pricingRegistry.Estimate(
            model,
            promptTokens,
            completionTokens,
            cachedTokens,
            reasoningTokens,
            cacheStorageTokenHours,
            at);

    private ILlmProvider GetOrCreateProvider(ModelConfig config)
    {
        var key = $"{config.Provider}:{config.Model}:{config.BaseUrl}{KeySuffix(config)}";
        // Two tiers may use one model with different reasoning: without this the first one created serves both.
        if (!string.IsNullOrWhiteSpace(config.ReasoningEffort))
            key += $":reasoning={config.ReasoningEffort.Trim().ToLowerInvariant()}";

        // ConcurrentDictionary + GetOrAdd: multiple cases process in parallel and hit a cold
        // provider cache at once; a plain Dictionary corrupts under that race (observed as
        // "non-concurrent collections must have exclusive access" on a fresh pod under load).
        // The factory may run more than once on contention, but that only wastes a throwaway
        // provider instance — GetOrAdd still stores exactly one.
        return _providers.GetOrAdd(key, _ => config.Provider.ToLowerInvariant() switch
        {
            "openai" or "anthropic" or "gpt" or "azure" => new OpenAiProvider(config, _loggerFactory.CreateLogger<OpenAiProvider>()),
            "gemini" or "google" => new GeminiProvider(config, _loggerFactory.CreateLogger<GeminiProvider>()),
            _ => throw new NotSupportedException($"LLM provider '{config.Provider}' not supported")
        });
    }
}

internal class ServiceUnavailableException(string service, Exception? inner = null)
    : Exception($"Service '{service}' is temporarily unavailable", inner);

/// <summary>
/// Thrown by providers when the request or response was blocked by content-safety filters.
/// Retrying the same model will almost certainly produce the same block, so LlmService
/// routes these directly to the Backup tier without retries on the primary.
/// </summary>
public class LlmContentBlockedException(string message, Exception? inner = null)
    : Exception(message, inner);
