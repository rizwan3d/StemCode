using StemCode.Application.Commands;

namespace StemCode.Web;

/// <summary>
/// The workspace tools panel: the StemCode command catalog, git for the selected
/// workspace, and MCP server configuration in StemCode's agent-profile.json files.
/// </summary>
public static class WorkspaceToolEndpoints
{
    public static void MapWorkspaceToolsApi(this WebApplication app)
    {
        RouteGroupBuilder api = app.MapGroup("/api");

        // ---- Commands ----------------------------------------------------------
        api.MapGet("/commands", (string? workspace, WorkspaceBrowser browser) =>
        {
            string? root = null;
            if (!string.IsNullOrWhiteSpace(workspace))
            {
                try { root = browser.ValidateSelection(workspace); }
                catch (Exception exception) when (IsPathError(exception)) { return BadRequest(exception); }
            }

            object[] builtIn = WebCommandPolicy.Commands
                .Select(command => (object)new { command.CommandName, command.Description, command.Usage, command.RequiresArgument, category = WebCommandPolicy.Category(command.CommandName), source = "stemcode" })
                .ToArray();
            object[] custom = [];
            if (root is not null)
            {
                try
                {
                    custom = CustomSlashCommandService.List(root)
                        .Select(command => (object)new { commandName = command.Command.TrimStart('/'), command.Description, command.Usage, command.RequiresArgument, category = "Custom", source = "custom" })
                        .ToArray();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
            return Results.Ok(new { commands = custom.Concat(builtIn) });
        });

        // ---- Git ---------------------------------------------------------------
        RouteGroupBuilder git = api.MapGroup("/git");
        git.MapGet("/status", (string? workspace, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, workspace, root => WebGit.GetStatusAsync(root, cancellationToken)));
        git.MapGet("/diff", (string? workspace, string? path, bool? staged, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, workspace, async root => new { diff = await WebGit.GetDiffAsync(root, path, staged ?? false, cancellationToken) }));
        git.MapPost("/stage", (GitPathsRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.StageAsync(root, request.Paths, cancellationToken)));
        git.MapPost("/unstage", (GitPathsRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.UnstageAsync(root, request.Paths, cancellationToken)));
        git.MapPost("/discard", (GitPathsRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.DiscardAsync(root, request.Paths, cancellationToken)));
        git.MapPost("/commit", (GitCommitRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.CommitAsync(root, request.Message ?? string.Empty, request.StageAll, request.Amend, cancellationToken)));
        git.MapPost("/branch", (GitBranchRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.SwitchBranchAsync(root, request.Name, request.Create, cancellationToken)));
        git.MapPost("/fetch", (GitWorkspaceRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.FetchAsync(root, cancellationToken)));
        git.MapPost("/pull", (GitWorkspaceRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.PullAsync(root, cancellationToken)));
        git.MapPost("/push", (GitWorkspaceRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.PushAsync(root, cancellationToken)));
        git.MapPost("/init", (GitWorkspaceRequest request, WorkspaceBrowser browser, CancellationToken cancellationToken) =>
            WithWorkspace(browser, request.Workspace, root => WebGit.InitAsync(root, cancellationToken)));

        // ---- MCP configuration -------------------------------------------------
        api.MapGet("/mcp", (string? workspace, WorkspaceBrowser browser) =>
        {
            try
            {
                string? root = string.IsNullOrWhiteSpace(workspace) ? null : browser.ValidateSelection(workspace);
                return Results.Ok(WebMcpConfig.List(root));
            }
            catch (Exception exception) when (IsPathError(exception)) { return BadRequest(exception); }
        });

        api.MapPut("/mcp/{name}", async (string name, SaveMcpServerRequest request, WorkspaceBrowser browser, AgentJobService jobs, CancellationToken cancellationToken) =>
        {
            try
            {
                (string scope, string path) = ResolveScope(browser, request.Scope, request.Workspace);
                McpServerEntry saved = await WebMcpConfig.SaveAsync(name, path, scope, request.Config ?? [], request.PreviousName, cancellationToken);
                jobs.ReloadRuntimes();
                return Results.Ok(saved);
            }
            catch (Exception exception) when (IsPathError(exception) || exception is InvalidOperationException) { return BadRequest(exception); }
        });

        api.MapDelete("/mcp/{name}", async (string name, string? scope, string? workspace, WorkspaceBrowser browser, AgentJobService jobs, CancellationToken cancellationToken) =>
        {
            try
            {
                (_, string path) = ResolveScope(browser, scope, workspace);
                if (!await WebMcpConfig.DeleteAsync(name, path, cancellationToken)) return Results.NotFound(new { error = "MCP server not found." });
                jobs.ReloadRuntimes();
                return Results.NoContent();
            }
            catch (Exception exception) when (IsPathError(exception) || exception is InvalidOperationException) { return BadRequest(exception); }
        });
    }

    private static (string Scope, string Path) ResolveScope(WorkspaceBrowser browser, string? scope, string? workspace)
    {
        if (string.Equals(scope, WebMcpConfig.WorkspaceScope, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(workspace)) throw new ArgumentException("Select a workspace first.");
            return (WebMcpConfig.WorkspaceScope, WebMcpConfig.WorkspaceConfigPath(browser.ValidateSelection(workspace)));
        }
        if (string.Equals(scope, WebMcpConfig.UserScope, StringComparison.OrdinalIgnoreCase))
            return (WebMcpConfig.UserScope, WebMcpConfig.UserConfigPath());
        throw new ArgumentException("Scope must be 'user' or 'workspace'.");
    }

    private static async Task<IResult> WithWorkspace<T>(WorkspaceBrowser browser, string? workspace, Func<string, Task<T>> action)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return Results.BadRequest(new { error = "Select a workspace first." });
        try
        {
            T result = await action(browser.ValidateSelection(workspace));
            return result is GitOperationResult { Success: false } failed
                ? Results.Json(new { error = failed.Output }, statusCode: StatusCodes.Status409Conflict)
                : Results.Ok(result);
        }
        catch (Exception exception) when (IsPathError(exception) || exception is InvalidOperationException) { return BadRequest(exception); }
    }

    private static bool IsPathError(Exception exception) => exception is UnauthorizedAccessException or IOException or ArgumentException;

    private static IResult BadRequest(Exception exception) => Results.BadRequest(new { error = exception.Message });
}
