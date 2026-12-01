using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Application.Commands;

internal sealed class ComputerCommandHandler(IComputerAccessSettings settings) : IReplCommandHandler
{
    internal const string UsageText = "/computer [status|enable|disable|reset] [project|global]";
    public string CommandName => "computer";
    public string Description => "Manage local desktop access for the current project or all projects.";
    public string Usage => UsageText;

    public Task<ReplCommandResult> ExecuteAsync(ReplCommandContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string action = context.Arguments.Count == 0 ? "status" : context.Arguments[0].ToLowerInvariant();
        string scope = context.Arguments.Count < 2 ? "project" : context.Arguments[1].ToLowerInvariant();
        if (scope is "universal" or "user") scope = "global";
        if (context.Arguments.Count > 2 || scope is not ("project" or "global") ||
            action is not ("status" or "enable" or "disable" or "reset" or "on" or "off"))
            return Task.FromResult(ReplCommandResult.Continue("Usage: " + UsageText, ReplFeedbackKind.Error));

        try
        {
            string workspace = context.Session.WorkspacePath;
            if (action != "status")
            {
                bool? enabled = action == "reset" ? null : action is "enable" or "on";
                if (scope == "global")
                    settings.SetGlobal(enabled);
                else
                    settings.SetProject(workspace, enabled);
            }

            ComputerAccessStatus status = settings.GetStatus(workspace);
            if (!status.Valid)
                return Task.FromResult(ReplCommandResult.Continue("Computer settings could not be read. Desktop access is disabled.", ReplFeedbackKind.Error));

            return Task.FromResult(ReplCommandResult.Continue(
                $"Computer access for this project: {(status.Enabled ? "enabled" : "disabled")} (source: {status.Source}).\n" +
                $"Project: {Format(status.Project)}; global: {Format(status.Global)}; environment fallback: {(status.EnvironmentEnabled ? "enabled" : "disabled")}.\n" +
                "Existing automatic approval settings are preserved. Screenshots and input still require individual approval. An interactive Windows, Linux X11/Wayland, or macOS session (Wayland observation only) is required."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or ArgumentException)
        {
            return Task.FromResult(ReplCommandResult.Continue($"Unable to update computer access: {ex.Message}", ReplFeedbackKind.Error));
        }
    }

    private static string Format(bool? value) => value switch { true => "enabled", false => "disabled", null => "inherit" };
}
