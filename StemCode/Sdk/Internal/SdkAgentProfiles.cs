using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Sdk.Internal;

internal static class SdkAgentProfiles
{
    public const string CompletionName = "sdk";

    public static IAgentProfile Completion { get; } = new AgentProfile
    {
        Name = CompletionName,
        Description = "Tool-free SDK provider profile with no ambient workspace context.",
        EnabledTools = new HashSet<string>(StringComparer.Ordinal),
        AllowDynamicTools = false,
        IncludeWorkspaceContext = false,
        PermissionIntent = new AgentProfilePermissionOverlay(
            AgentProfileEditMode.ReadOnly,
            AgentProfileShellMode.SafeInspectionOnly,
            "Tool-free SDK completion profile.")
    };
}
