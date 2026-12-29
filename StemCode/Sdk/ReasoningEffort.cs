namespace StemCode.Sdk;

/// <summary>Provider reasoning effort requested for SDK conversations.</summary>
public enum ReasoningEffort
{
    None,
    Minimal,
    Low,
    Medium,
    High,
    XHigh,
    Max
}

internal static class ReasoningEffortNames
{
    public static string ToOption(ReasoningEffort reasoningEffort) => reasoningEffort switch
    {
        ReasoningEffort.None => Application.Models.ReasoningEffortOptions.None,
        ReasoningEffort.Minimal => Application.Models.ReasoningEffortOptions.Minimal,
        ReasoningEffort.Low => Application.Models.ReasoningEffortOptions.Low,
        ReasoningEffort.Medium => Application.Models.ReasoningEffortOptions.Medium,
        ReasoningEffort.High => Application.Models.ReasoningEffortOptions.High,
        ReasoningEffort.XHigh => Application.Models.ReasoningEffortOptions.XHigh,
        ReasoningEffort.Max => Application.Models.ReasoningEffortOptions.Max,
        _ => throw new ArgumentOutOfRangeException(nameof(reasoningEffort))
    };
}
