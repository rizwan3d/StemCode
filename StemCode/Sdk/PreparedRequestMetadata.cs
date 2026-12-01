using StemCode.Domain.Models;

namespace StemCode.Sdk;

/// <summary>Prompt-free diagnostics for a provider request that is ready to send.</summary>
public sealed record PreparedRequestMetadata(
    string Provider,
    string? Endpoint,
    string Model,
    int ToolCount,
    string? ReasoningEffort,
    string? ThinkingMode,
    OpenAiTransport OpenAiTransport);
