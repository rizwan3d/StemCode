using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Application.Permissions;

internal sealed class SelectionPermissionApprovalPrompt : IPermissionApprovalPrompt
{
    private readonly ISelectionPrompt _selectionPrompt;

    public SelectionPermissionApprovalPrompt(ISelectionPrompt selectionPrompt)
    {
        _selectionPrompt = selectionPrompt;
    }

    public Task<PermissionApprovalChoice> PromptAsync(
        PermissionApprovalRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Request.ToolName is StemCode.Application.Tools.AgentToolNames.ComputerScreen or StemCode.Application.Tools.AgentToolNames.ComputerInput)
        {
            return _selectionPrompt.PromptAsync(new SelectionPromptRequest<PermissionApprovalChoice>(
                PermissionRequestDisplayFormatter.BuildApprovalTitle(request.Request),
                [
                    new SelectionPromptOption<PermissionApprovalChoice>("Deny once", PermissionApprovalChoice.DenyOnce, "Do not access the desktop."),
                    new SelectionPromptOption<PermissionApprovalChoice>("Allow once", PermissionApprovalChoice.AllowOnce, "Run only this desktop action.")
                ],
                PermissionRequestDisplayFormatter.BuildPromptDescription(request) +
                    "\n\nSwitch back to the intended window within three seconds after approval, or select a safe area in the Wayland capture dialog. Screenshots are sent as images to the configured provider. Clipboard reads expose the current plain text to the provider and may be saved in conversation or audit history; writes replace the clipboard. Background presses act on the named button without requiring foreground focus. Do not approve sensitive screens or credentials.",
                DefaultIndex: 0,
                AllowCancellation: true,
                AutoSelectAfter: null), cancellationToken);
        }

        SelectionPromptRequest<PermissionApprovalChoice> selectionRequest = new(
            PermissionRequestDisplayFormatter.BuildApprovalTitle(request.Request),
            [
                new SelectionPromptOption<PermissionApprovalChoice>(
                    "Allow once",
                    PermissionApprovalChoice.AllowOnce,
                    "Run this request now without saving an override."),
                new SelectionPromptOption<PermissionApprovalChoice>(
                    $"Allow for {request.AgentName}",
                    PermissionApprovalChoice.AllowForAgent,
                    "Remember an allow override for this exact pattern on the current agent."),
                new SelectionPromptOption<PermissionApprovalChoice>(
                    "Deny once",
                    PermissionApprovalChoice.DenyOnce,
                    "Block this request now but keep prompting in the future."),
                new SelectionPromptOption<PermissionApprovalChoice>(
                    $"Deny for {request.AgentName}",
                    PermissionApprovalChoice.DenyForAgent,
                    "Remember a deny override for this exact pattern on the current agent.")
            ],
            PermissionRequestDisplayFormatter.BuildPromptDescription(request),
            DefaultIndex: 0,
            AllowCancellation: true,
            AutoSelectAfter: TimeSpan.FromSeconds(10));

        return _selectionPrompt.PromptAsync(selectionRequest, cancellationToken);
    }
}
