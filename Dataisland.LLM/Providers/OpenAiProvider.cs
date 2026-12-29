using System.ClientModel;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Chat;

namespace Dataisland.LLM.Providers;

public class OpenAiProvider : ILlmProvider
{
    private readonly ChatClient _client;
    private readonly string _model;
    private readonly string? _reasoningEffort;
    private readonly ILogger<OpenAiProvider> _logger;

    public OpenAiProvider(ModelConfig config, ILogger<OpenAiProvider> logger)
    {
        _logger = logger;
        _model = config.Model;
        _reasoningEffort = config.ReasoningEffort;

        var options = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(config.BaseUrl))
            options.Endpoint = new Uri(config.BaseUrl);

        var client = new OpenAIClient(new ApiKeyCredential(config.ApiKey!), options);
        _client = client.GetChatClient(config.Model);
    }

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        var options = BuildOptions(request, _reasoningEffort);
        var messages = BuildMessages(request);

        var response = await _client.CompleteChatAsync(messages, options, ct);
        return MapCompletion(response.Value, request.Model, options);
    }

    internal LlmResponse MapCompletion(ChatCompletion value, string model, ChatCompletionOptions options)
    {
        var isTruncated = value.FinishReason == ChatFinishReason.Length;
        var text = value.Content.Count > 0 ? value.Content[0].Text : null;
        if (text is null && !isTruncated)
        {
            _logger.LogWarning("OpenAI model {Model} returned no text content. FinishReason: {FinishReason}",
                _model, value.FinishReason);
        }

        // OpenAI's OutputTokenCount INCLUDES reasoning tokens on o-series / gpt-5 models.
        // Subtract them so CompletionTokens reflects only the visible answer and reasoning
        // cost is tracked separately (same convention as Gemini's CandidatesTokenCount which
        // already excludes thoughtsTokenCount).
        var reasoningTokens = value.Usage?.OutputTokenDetails?.ReasoningTokenCount ?? 0;
        var observedOutputTokens = value.Usage?.OutputTokenCount;
        var outputTokens = observedOutputTokens ?? 0;
        var visibleOutputTokens = outputTokens - reasoningTokens;
        if (visibleOutputTokens < 0) visibleOutputTokens = outputTokens;
        var cachedTokens = value.Usage?.InputTokenDetails?.CachedTokenCount ?? 0;

        return new LlmResponse(
            Content: text ?? string.Empty,
            PromptTokens: value.Usage?.InputTokenCount ?? 0,
            CompletionTokens: visibleOutputTokens,
            Model: model
        )
        {
            CachedTokens = cachedTokens,
            ReasoningTokens = reasoningTokens,
            IsTruncated = isTruncated,
            TruncationDetails = isTruncated ? new(observedOutputTokens, options.MaxOutputTokenCount) : null
        };
    }

    public async IAsyncEnumerable<string> CompleteStreamingAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var options = BuildOptions(request, _reasoningEffort);
        var messages = BuildMessages(request);

        await foreach (var update in _client.CompleteChatStreamingAsync(messages, options, ct))
        {
            foreach (var part in update.ContentUpdate)
            {
                if (part.Text is not null)
                    yield return part.Text;
            }
        }
    }

    /// <summary>ModelConfig.ReasoningEffort as the request carries it; null = the parameter is not sent.</summary>
    internal static ChatReasoningEffortLevel? ReasoningLevel(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return ChatReasoningEffortLevel.Low;
        var effort = configured.Trim().ToLowerInvariant();
        // An extensible string enum: a value this SDK version does not name is sent as written.
        // A bare null would go through the type's implicit string conversion and be sent as an empty value.
        return effort == "omit" ? (ChatReasoningEffortLevel?)null : new ChatReasoningEffortLevel(effort);
    }

    internal static ChatCompletionOptions BuildOptions(LlmRequest request, string? reasoningEffort = null)
    {
        var options = new ChatCompletionOptions
        {
            Temperature = request.Temperature,
            // Cap reasoning effort on o-series/gpt-5 models. These prompts are classifiers,
            // extractors, and formatters — the chain-of-thought doesn't improve output quality
            // but burns reasoning tokens priced at the output rate. Non-reasoning models
            // ignore this field. Low unless ModelConfig.ReasoningEffort says otherwise.
            ReasoningEffortLevel = ReasoningLevel(reasoningEffort),
        };
        if (request.MaxTokens.HasValue)
            options.MaxOutputTokenCount = request.MaxTokens.Value;

        // Set response format for structured output
        if (request.ResponseFormat == LlmResponseFormat.JsonSchema && request.JsonSchema is not null)
        {
            options.ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(
                jsonSchemaFormatName: request.JsonSchemaName ?? "response",
                jsonSchema: BinaryData.FromString(request.JsonSchema),
                jsonSchemaIsStrict: true);
        }
        else if (request.ResponseFormat == LlmResponseFormat.Json)
        {
            options.ResponseFormat = ChatResponseFormat.CreateJsonObjectFormat();
        }

        return options;
    }

    private static List<ChatMessage> BuildMessages(LlmRequest request)
    {
        var messages = new List<ChatMessage>();

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            messages.Add(ChatMessage.CreateSystemMessage(request.SystemPrompt));

        foreach (var msg in request.Messages)
        {
            if (msg.Role.Equals("user", StringComparison.OrdinalIgnoreCase) && msg.Images is { Count: > 0 })
            {
                var parts = new List<ChatMessageContentPart>();
                if (!string.IsNullOrEmpty(msg.Content))
                    parts.Add(ChatMessageContentPart.CreateTextPart(msg.Content));
                foreach (var img in msg.Images)
                    parts.Add(ChatMessageContentPart.CreateImagePart(
                        BinaryData.FromBytes(img.Data), img.MimeType));
                messages.Add(ChatMessage.CreateUserMessage(parts));
                continue;
            }

            messages.Add(msg.Role.ToLowerInvariant() switch
            {
                "user" => ChatMessage.CreateUserMessage(msg.Content),
                "assistant" => ChatMessage.CreateAssistantMessage(msg.Content),
                "system" => ChatMessage.CreateSystemMessage(msg.Content),
                _ => ChatMessage.CreateUserMessage(msg.Content)
            });
        }

        return messages;
    }

    // OpenAI caches prompt prefixes automatically (no explicit cache handle), so there is nothing
    // to create/reference here. Returning null makes callers send the full prompt as before.
    public Task<string?> CreateContextCacheAsync(
        string? systemInstruction, IReadOnlyList<LlmMessage> contents, TimeSpan ttl,
        CancellationToken ct = default) => Task.FromResult<string?>(null);

    public Task DeleteContextCacheAsync(string cacheName, CancellationToken ct = default) => Task.CompletedTask;
}
