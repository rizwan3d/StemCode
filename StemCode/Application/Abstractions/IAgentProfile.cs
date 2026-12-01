using StemCode.Application.Models;

namespace StemCode.Application.Abstractions;

public interface IAgentProfile
{
    string Name { get; }

    AgentProfileMode Mode { get; }

    string Description { get; }

    string? SystemPrompt { get; }

    IReadOnlySet<string> EnabledTools { get; }

    /// <summary>Whether unlisted custom and MCP tools may be exposed.</summary>
    bool AllowDynamicTools => true;

    /// <summary>
    /// Whether workspace instructions, profile overrides, skills, memory, and
    /// session state may be appended to this profile's prompt.
    /// </summary>
    bool IncludeWorkspaceContext => true;

    AgentProfilePermissionOverlay PermissionIntent { get; }

    /// <summary>
    /// Whether tool results should render their complete output (<see langword="true"/>)
    /// or the compact preview (<see langword="false"/>) while this profile is active.
    /// <see langword="null"/> means the profile expresses no preference and the session default applies.
    /// </summary>
    bool? FullToolOutput { get; }
}
