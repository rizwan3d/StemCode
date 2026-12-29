using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Sdk;

/// <summary>A tool call that needs a decision before it runs.</summary>
public sealed record StemToolApprovalRequest(
    string AgentName,
    string ToolName,
    string ToolKind,
    IReadOnlyList<string> ToolTags,
    IReadOnlyList<string> Subjects,
    string Reason);

/// <summary>
/// Decides whether a tool call that requires approval may run. Return
/// <see cref="PermissionApprovalChoice.AllowForAgent"/> or
/// <see cref="PermissionApprovalChoice.DenyForAgent"/> to remember the decision
/// for the same pattern for the rest of the session.
/// </summary>
public delegate ValueTask<PermissionApprovalChoice> StemToolApprovalHandler(
    StemToolApprovalRequest request,
    CancellationToken cancellationToken);

internal sealed class DelegatePermissionApprovalPrompt(StemToolApprovalHandler handler) : IPermissionApprovalPrompt
{
    public async Task<PermissionApprovalChoice> PromptAsync(
        PermissionApprovalRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        PermissionRequestDescriptor descriptor = request.Request;
        return await handler(
            new StemToolApprovalRequest(
                request.AgentName,
                descriptor.ToolName,
                descriptor.ToolKind,
                descriptor.ToolTags,
                descriptor.Subjects,
                request.Reason),
            cancellationToken).ConfigureAwait(false);
    }
}
