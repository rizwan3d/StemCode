using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Application.Commands;

internal sealed class ComputerCommandHandler(IComputerAccessSettings settings, IComputerSessionControls? sessions = null, IComputerApplicationPolicy? applications = null) : IReplCommandHandler
{
    internal const string UsageText = "/computer [status|enable|disable|reset] [project|global] | reserve | release | app [list|allow NAME|deny NAME|reset NAME|restrict on|off]";
    public string CommandName => "computer";
    public string Description => "Manage local desktop access for the current project or all projects.";
    public string Usage => UsageText;

    public Task<ReplCommandResult> ExecuteAsync(ReplCommandContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string action = context.Arguments.Count == 0 ? "status" : context.Arguments[0].ToLowerInvariant();
        if (action is "reserve" or "release" or "app")
            return Task.FromResult(ExecuteControl(context, action));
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
                (sessions is null ? "" : sessions.Status(context.Session.SessionId) + "\n") +
                "Existing automatic approval settings are preserved. Screenshots and input still require individual approval. An interactive Windows, Linux X11/Wayland, or macOS session (Wayland observation only) is required."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or ArgumentException)
        {
            return Task.FromResult(ReplCommandResult.Continue($"Unable to update computer access: {ex.Message}", ReplFeedbackKind.Error));
        }
    }

    private ReplCommandResult ExecuteControl(ReplCommandContext context, string action)
    {
        try
        {
            var args = context.Arguments;
            if (action is "reserve" or "release")
            {
                if (args.Count != 1 || sessions is null) throw new ArgumentException(UsageText);
                if (action == "reserve")
                {
                    if (!settings.GetStatus(context.Session.WorkspacePath).Enabled)
                        throw new InvalidOperationException("Enable computer access first.");
                    sessions.Reserve(context.Session.SessionId);
                }
                else sessions.Release();
                return ReplCommandResult.Continue(sessions.Status(context.Session.SessionId));
            }
            if (applications is null || args.Count < 2) throw new ArgumentException(UsageText);
            string operation = args[1].ToLowerInvariant();
            string value = string.Join(' ', args.Skip(2));
            if (operation == "list" && args.Count == 2) return ReplCommandResult.Continue(applications.Describe());
            if (operation == "restrict" && args.Count == 3 && value is "on" or "off")
                applications.SetRestricted(value == "on");
            else if (operation is "allow" or "deny" or "reset" && args.Count >= 3)
                applications.Set(value, operation == "reset" ? null : operation == "allow");
            else throw new ArgumentException(UsageText);
            return ReplCommandResult.Continue(applications.Describe());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or ArgumentException)
        {
            return ReplCommandResult.Continue(ex.Message, ReplFeedbackKind.Error);
        }
    }

    private static string Format(bool? value) => value switch { true => "enabled", false => "disabled", null => "inherit" };
}
