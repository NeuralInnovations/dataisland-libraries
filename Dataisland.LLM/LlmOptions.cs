using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;

namespace Dataisland.LLM;

public class LlmOptions
{
    public ModelConfig Simple { get; set; } = new();
    public ModelConfig Normal { get; set; } = new();
    public ModelConfig Advanced { get; set; } = new();
    public ModelConfig Backup { get; set; } = new();
    public ModelConfig? Whisper { get; set; }
    public ModelConfig? ImageGen { get; set; }
    public ModelConfig? Vision { get; set; }

    /// <summary>LLM:LightModelConfig — the model of <see cref="ModelTier.Light"/>. Null (default): there is none, and the
    /// tier answers from <see cref="Normal"/>.</summary>
    public ModelConfig? Light { get; set; }

    /// <summary>
    /// LLM:IsolateByApiKey. On: the circuit breaker and the provider client are kept per API key, so a Backup tier that
    /// runs the primary's model on another key is really called with its own key; and an exhausted or invalid key is not
    /// retried — the call goes straight to Backup. Off (default): both are shared by model, as before — with the same model
    /// in both tiers the Backup key is never used.
    /// </summary>
    public bool IsolateByApiKey { get; set; }
}

public class ModelConfig
{
    public string Provider { get; set; } = "openai";
    public string Model { get; set; } = "";
    public string? ApiKey { get; set; }
    public string? BaseUrl { get; set; }
    public float Temperature { get; set; } = 0.7f;
    public int? MaxTokens { get; set; }
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>Cost per 1K input (prompt) tokens in dollars. Used for cost tracking metrics.</summary>
    public decimal InputTokenCostPer1K { get; set; }

    /// <summary>Cost per 1K output (completion) tokens in dollars. Used for cost tracking metrics.</summary>
    public decimal OutputTokenCostPer1K { get; set; }

    /// <summary>
    /// Cost per 1K reasoning/thinking tokens in dollars. For OpenAI o-series (o1, o3, gpt-5-mini)
    /// reasoning tokens are billed at the output rate (defaults to <see cref="OutputTokenCostPer1K"/>
    /// when unset). Some providers offer separate pricing — set explicitly to override.
    /// </summary>
    public decimal ReasoningTokenCostPer1K { get; set; }

    /// <summary>
    /// Gemini "thinking" budget (tokens). Only used by the Gemini provider.
    /// <list type="bullet">
    /// <item><c>null</c> (default) — treated as 0. Thinking is opt-in because it bills at the output rate.</item>
    /// <item><c>0</c> — disabled. Works on Flash / Flash-Lite. Pro ignores 0 and enforces a 128-token
    ///   mandatory minimum (Google API behaviour, not ours).</item>
    /// <item>Positive int — explicit budget. Per Google docs: Pro min=128, Flash min=0, max=32768.</item>
    /// </list>
    /// Recommended Pro values when you opt in: 512 for extraction/classification,
    /// 1024 for clinical reasoning, 2048 when outputs are consistently shallow.
    /// </summary>
    public int? ThinkingBudget { get; set; }

    /// <summary>
    /// The <c>reasoning_effort</c> sent to an OpenAI-compatible endpoint. Only used by the OpenAI provider.
    /// <list type="bullet">
    /// <item><c>null</c> (default) — <c>low</c>, as before this setting existed.</item>
    /// <item><c>omit</c> — the parameter is not sent (a server that rejects it, or whose own default is wanted).</item>
    /// <item>anything else — sent as written: the names differ between servers (<c>none</c>, <c>off</c>, <c>minimal</c>).</item>
    /// </list>
    /// Needed for self-hosted and open models: Qwen4 reads <c>low</c> as "think", not as "do not think".
    /// </summary>
    public string? ReasoningEffort { get; set; }

    // Aliases for Infisical JSON format: {"modelName":"...", "modelFamily":"..."}
    [JsonPropertyName("modelName")]
    public string? ModelName { set => Model = value ?? Model; get => null; }

    [JsonPropertyName("modelFamily")]
    public string? ModelFamily { set => Provider = value ?? Provider; get => null; }

    [JsonPropertyName("apiBase")]
    public string? ApiBase { set => BaseUrl = value ?? BaseUrl; get => null; }

    [JsonPropertyName("inputTokenCost")]
    public decimal? InputTokenCost { set { if (value.HasValue) InputTokenCostPer1K = value.Value; } get => null; }

    [JsonPropertyName("outputTokenCost")]
    public decimal? OutputTokenCost { set { if (value.HasValue) OutputTokenCostPer1K = value.Value; } get => null; }

    [JsonPropertyName("reasoningTokenCost")]
    public decimal? ReasoningTokenCost { set { if (value.HasValue) ReasoningTokenCostPer1K = value.Value; } get => null; }

    internal ModelConfig WithApiKey(string? apiKey)
    {
        var copy = (ModelConfig)MemberwiseClone();
        copy.ApiKey = apiKey;
        return copy;
    }

    internal bool IsConfigured => !string.IsNullOrEmpty(Model);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static ModelConfig FromJson(string json) =>
        JsonSerializer.Deserialize<ModelConfig>(json, JsonOptions)
        ?? throw new InvalidOperationException($"Failed to parse model config JSON: {json}");
}

public static class LlmOptionsExtensions
{
    /// <summary>
    /// Load LLM options from JSON env vars.
    /// LLM__SimpleModelConfig is required; Normal, Advanced, Backup fall back to Simple if not set.
    /// Accepts both formats: {"model":"...","provider":"..."} and {"modelName":"...","modelFamily":"..."}
    /// </summary>
    public static LlmOptions GetLlmOptions(this IConfiguration configuration)
    {
        // .NET EnvironmentVariablesConfigurationProvider converts __ to : in env var names,
        // so LLM__SimpleModelConfig env var becomes LLM:SimpleModelConfig config key.
        // Try all known key formats for compatibility.
        var simple = configuration["LLM:SimpleModelConfig"] ?? configuration["LLM__SimpleModelConfig"]
            ?? configuration["SIMPLE_MODEL_CONFIG"]
            ?? throw new InvalidOperationException("LLM__SimpleModelConfig env var is required");
        var normal = configuration["LLM:NormalModelConfig"] ?? configuration["LLM__NormalModelConfig"]
            ?? configuration["NORMAL_MODEL_CONFIG"];
        var advanced = configuration["LLM:AdvancedModelConfig"] ?? configuration["LLM__AdvancedModelConfig"]
            ?? configuration["ADVANCED_MODEL_CONFIG"];
        var backup = configuration["LLM:BackupModelConfig"] ?? configuration["LLM__BackupModelConfig"]
            ?? configuration["BACKUP_MODEL_CONFIG"];
        var vision = configuration["LLM:VisionModelConfig"] ?? configuration["LLM__VisionModelConfig"]
            ?? configuration["VISION_MODEL_CONFIG"];
        var light = configuration["LLM:LightModelConfig"] ?? configuration["LLM__LightModelConfig"];

        var simpleConfig = ModelConfig.FromJson(simple);
        return new LlmOptions
        {
            Simple = simpleConfig,
            Normal = !string.IsNullOrWhiteSpace(normal) ? ModelConfig.FromJson(normal) : simpleConfig,
            Advanced = !string.IsNullOrWhiteSpace(advanced) ? ModelConfig.FromJson(advanced) : simpleConfig,
            Backup = !string.IsNullOrWhiteSpace(backup) ? ModelConfig.FromJson(backup) : simpleConfig,
            Vision = !string.IsNullOrWhiteSpace(vision) ? ModelConfig.FromJson(vision) : null,
            Light = !string.IsNullOrWhiteSpace(light) ? ModelConfig.FromJson(light) : null,
            IsolateByApiKey = bool.TryParse(
                configuration["LLM:IsolateByApiKey"] ?? configuration["LLM__IsolateByApiKey"], out var isolate) && isolate,
        };
    }
}
