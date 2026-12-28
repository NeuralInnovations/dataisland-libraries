using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Dataisland.LLM;

internal sealed record LlmTruncationDetails(long? ObservedOutputTokens, int? OutputTokenLimit);

/// <summary>Records output token limits at the point where a caller observes a provider attempt.</summary>
public static class LlmTruncationTelemetry
{
    private static readonly ConditionalWeakTable<Exception, LlmTruncationDetails> MarkedExceptions = new();
    private static readonly EventId WarningEvent = new(264, "LlmResponseTruncated");
    private static readonly Func<WarningState, Exception?, string> FormatWarning = static (state, _) => state.ToString();

    internal static void MarkException(Exception exception, LlmTruncationDetails details) =>
        MarkedExceptions.AddOrUpdate(exception, details);

    internal static bool IsMarkedException(Exception exception) => MarkedExceptions.TryGetValue(exception, out _);

    public static void RecordResponse(ILogger logger, string phase, string model, ModelTier tier, LlmResponse response)
    {
        if (response.IsTruncated)
            Record(logger, phase, model, tier, response.TruncationDetails);
    }

    public static bool RecordException(ILogger logger, string phase, string model, ModelTier tier, Exception exception)
    {
        if (!MarkedExceptions.TryGetValue(exception, out var details))
            return false;

        Record(logger, phase, model, tier, details);
        return true;
    }

    private static void Record(ILogger logger, string phase, string model, ModelTier tier, LlmTruncationDetails? details)
    {
        LlmMetrics.PhaseTruncatedResponsesTotal.WithLabels(phase, model, tier.ToString()).Inc();
        logger.Log(LogLevel.Warning, WarningEvent,
            new WarningState(phase, model, details?.ObservedOutputTokens, details?.OutputTokenLimit),
            null, FormatWarning);
    }

    /// <summary>Allows a log guard to forward the recorder's exact payload-free warning.</summary>
    public static void TryForwardWarning<TState>(ILogger logger, LogLevel level, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (level == LogLevel.Warning && eventId.Id == WarningEvent.Id && eventId.Name == WarningEvent.Name
            && exception is null && state is WarningState warning && ReferenceEquals(formatter, FormatWarning))
        {
            logger.Log(LogLevel.Warning, WarningEvent, warning, null, FormatWarning);
        }
    }

    private sealed class WarningState(string phase, string model, long? outputTokens, int? outputTokenLimit)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private const string Template =
            "LLM response truncated at output token limit for phase {Phase}, model {Model} (output tokens={OutputTokens}, limit={OutputTokenLimit})";

        private readonly string _phase = phase;
        private readonly string _model = model;
        private readonly long? _outputTokens = outputTokens;
        private readonly int? _outputTokenLimit = outputTokenLimit;

        public int Count => 5;

        public KeyValuePair<string, object?> this[int index] => index switch
        {
            0 => new("Phase", _phase),
            1 => new("Model", _model),
            2 => new("OutputTokens", _outputTokens),
            3 => new("OutputTokenLimit", _outputTokenLimit),
            4 => new("{OriginalFormat}", Template),
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            for (var index = 0; index < Count; index++)
                yield return this[index];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() =>
            $"LLM response truncated at output token limit for phase {_phase}, model {_model} " +
            $"(output tokens={_outputTokens?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}, " +
            $"limit={_outputTokenLimit?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"})";
    }
}
