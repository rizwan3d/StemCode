using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Sdk;

/// <summary>A caller-defined SDK profile.</summary>
public sealed class AgentProfile : IAgentProfile
{
    public string Name { get; init; } = "custom";

    public AgentProfileMode Mode { get; init; } = AgentProfileMode.Primary;

    public string Description { get; init; } = "Custom SDK profile.";

    public string? SystemPrompt { get; init; }

    public IReadOnlySet<string> EnabledTools { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public bool AllowDynamicTools { get; init; }

    public bool IncludeWorkspaceContext { get; init; }

    public AgentProfilePermissionOverlay PermissionIntent { get; init; } = new(
        AgentProfileEditMode.ReadOnly,
        AgentProfileShellMode.SafeInspectionOnly,
        "SDK profile; permissions are only relevant when tools are enabled.");

    public bool? FullToolOutput { get; init; }

    /// <summary>Controls storage when this profile is selected through the SDK builder.</summary>
    public PersistenceMode Persistence { get; init; } = PersistenceMode.Default;
}

public enum PersistenceMode
{
    Default,
    MemoryOnly
}
