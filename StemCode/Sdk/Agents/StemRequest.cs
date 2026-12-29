using StemCode.Application.Models;

namespace StemCode.Sdk;

/// <summary>One request to an <see cref="IStemAgent"/>.</summary>
public sealed record StemRequest
{
    public StemRequest(string prompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        Prompt = prompt;
    }

    /// <summary>The user prompt.</summary>
    public string Prompt { get; init; }

    /// <summary>Optional attachments (files, images) sent with the prompt.</summary>
    public IReadOnlyList<ConversationAttachment> Attachments { get; init; } = [];

    /// <summary>Per-run options. Null uses the agent's configured defaults.</summary>
    public StemRunOptions? Options { get; init; }

    public static implicit operator StemRequest(string prompt) => new(prompt);
}

/// <summary>
/// Options that apply to a single run only. Anything left null falls back to
/// the agent's configuration; nothing here is persisted into the session.
/// </summary>
public sealed record StemRunOptions
{
    /// <summary>Model to use for this run only.</summary>
    public string? ModelId { get; init; }

    /// <summary>Reasoning effort for this run only.</summary>
    public ReasoningEffort? ReasoningEffort { get; init; }

    /// <summary>Turns provider thinking on or off for this run only.</summary>
    public bool? ThinkingEnabled { get; init; }

    /// <summary>Extra instructions appended to the prompt for this run.</summary>
    public string? AdditionalInstructions { get; init; }

    /// <summary>
    /// JSON Schema the final answer must match. The answer is validated and the
    /// agent is asked to correct it when it does not match. The typed
    /// <see cref="StemAgentExtensions.RunAsync{T}(IStemAgent, StemRequest, System.Text.Json.Serialization.Metadata.JsonTypeInfo{T}, StemSession?, CancellationToken)"/>
    /// overload fills this in from a .NET type.
    /// </summary>
    public string? ResponseSchema { get; init; }

    /// <summary>How many answers may be attempted when a response schema is set. Default 3.</summary>
    public int MaxStructuredOutputAttempts { get; init; } = 3;

    /// <summary>Receives assistant text as it streams for this run.</summary>
    public Action<string>? OnAssistantText { get; init; }

    /// <summary>Free-form values for middleware and custom agents.</summary>
    public IReadOnlyDictionary<string, object?>? Properties { get; init; }
}
