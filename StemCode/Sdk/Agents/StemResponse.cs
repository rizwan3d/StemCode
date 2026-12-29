using System.Text.Json.Serialization.Metadata;
using StemCode.Application.Models;

namespace StemCode.Sdk;

/// <summary>The completed answer from an <see cref="IStemAgent"/> run.</summary>
public sealed record StemResponse
{
    public StemResponse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Text = text;
    }

    /// <summary>The final assistant text (normalized JSON when a response schema was set).</summary>
    public string Text { get; init; }

    /// <summary>Reasoning text the model surfaced, if any.</summary>
    public string? Reasoning { get; init; }

    /// <summary>Id of the agent that produced the response.</summary>
    public string? AgentId { get; init; }

    /// <summary>Id of the session the run used.</summary>
    public string? SessionId { get; init; }

    /// <summary>Token usage, when the provider reported it.</summary>
    public StemUsage? Usage { get; init; }

    /// <summary>The underlying StemCode turn result, when the response came from a StemCode agent.</summary>
    public ConversationTurnResult? TurnResult { get; init; }

    /// <summary>Free-form values set by agents and middleware.</summary>
    public IReadOnlyDictionary<string, object?> Properties { get; init; } = new Dictionary<string, object?>();

    /// <summary>Deserializes <see cref="Text"/> as JSON into <typeparamref name="T"/>.</summary>
    public T Deserialize<T>(JsonTypeInfo<T> typeInfo)
    {
        return StemStructuredOutput.Deserialize(Text, typeInfo);
    }
}

/// <summary>A response whose text was parsed into a typed value.</summary>
public sealed record StemResponse<T>(StemResponse Response, T Value);

/// <summary>Estimated token usage and timing for a run.</summary>
public sealed record StemUsage(int InputTokens, int OutputTokens, int CachedInputTokens, TimeSpan Elapsed)
{
    public int TotalTokens => InputTokens + OutputTokens;

    internal static StemUsage? FromMetrics(ConversationTurnMetrics? metrics)
    {
        return metrics is null
            ? null
            : new StemUsage(
                metrics.EstimatedInputTokens,
                metrics.EstimatedOutputTokens,
                metrics.CachedInputTokens,
                metrics.Elapsed);
    }
}
