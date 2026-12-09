using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Application.Profiles;
using StemCode.Sdk.Internal;

namespace StemCode.Sdk;

/// <summary>A selectable agent profile: a built-in one or one defined by a workspace.</summary>
public sealed record AgentProfileInfo(string Name, string Description, bool IsSubagent);

/// <summary>
/// Lists the agent profiles a session can use, without creating one: the built-in
/// profiles plus any defined in the workspace's <c>.stemcode</c> folder.
/// </summary>
public static class StemCodeAgentProfiles
{
    public static IReadOnlyList<AgentProfileInfo> List(string? workspaceRoot = null)
    {
        IAgentProfileResolver resolver = string.IsNullOrWhiteSpace(workspaceRoot)
            ? new BuiltInAgentProfileResolver()
            : new BuiltInAgentProfileResolver(new FixedWorkspaceRootProvider(workspaceRoot));

        return resolver.List()
            .Select(static profile => new AgentProfileInfo(
                profile.Name,
                profile.Description,
                profile.Mode == AgentProfileMode.Subagent))
            .ToArray();
    }
}
