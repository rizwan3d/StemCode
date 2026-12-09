using System.Diagnostics;
using System.Text;

namespace StemCode.Web;

public sealed record GitFileChange(string Path, string Index, string WorkTree, string? OriginalPath)
{
    public bool Staged => Index is not " " and not "?" and not "!";
    public bool Unstaged => WorkTree is not " ";
    public bool Untracked => Index == "?";
}

public sealed record GitCommitSummary(string Hash, string ShortHash, string Author, string When, string Subject);

public sealed record GitStatus(
    bool IsRepository,
    bool GitAvailable,
    string? Root,
    string? Branch,
    string? Upstream,
    int Ahead,
    int Behind,
    IReadOnlyList<GitFileChange> Changes,
    IReadOnlyList<string> Branches,
    IReadOnlyList<string> Remotes,
    IReadOnlyList<GitCommitSummary> Log,
    string? Message = null);

public sealed record GitOperationResult(bool Success, string Output);

public sealed record GitPathsRequest(string Workspace, IReadOnlyList<string>? Paths);
public sealed record GitCommitRequest(string Workspace, string Message, bool StageAll = false, bool Amend = false);
public sealed record GitBranchRequest(string Workspace, string Name, bool Create = false);
public sealed record GitWorkspaceRequest(string Workspace);

/// <summary>
/// Git operations for a workspace the server allows. Commands run with the
/// argument list API (never a shell), never prompt for credentials, and time out.
/// File arguments are resolved against the workspace and must stay inside it.
/// </summary>
public static class WebGit
{
    public const int MaxDiffChars = 400_000;
    private static readonly TimeSpan LocalTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(120);

    public static async Task<GitStatus> GetStatusAsync(string workspace, CancellationToken cancellationToken)
    {
        GitRun top = await RunAsync(workspace, ["rev-parse", "--show-toplevel"], cancellationToken);
        if (top.ExitCode == -1)
            return Empty(gitAvailable: false, top.Error);
        if (top.ExitCode != 0)
            return Empty(gitAvailable: true, "This workspace is not a git repository.");

        string root = Path.GetFullPath(top.Output.Trim());
        GitRun status = await RunAsync(workspace, ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--", "."], cancellationToken);
        if (status.ExitCode != 0) return Empty(gitAvailable: true, Trim(status.Error, "git status failed."));

        string? branch = null, upstream = null;
        int ahead = 0, behind = 0;
        List<GitFileChange> changes = [];
        string[] records = status.Output.Split('\0');
        for (int index = 0; index < records.Length; index++)
        {
            string record = records[index];
            if (record.Length == 0) continue;
            if (record.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                string head = record["# branch.head ".Length..];
                branch = head == "(detached)" ? null : head;
            }
            else if (record.StartsWith("# branch.upstream ", StringComparison.Ordinal)) upstream = record["# branch.upstream ".Length..];
            else if (record.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                string[] counts = record["# branch.ab ".Length..].Split(' ');
                if (counts.Length == 2)
                {
                    int.TryParse(counts[0].TrimStart('+'), out ahead);
                    int.TryParse(counts[1].TrimStart('-'), out behind);
                }
            }
            else if (record[0] is '1' or 'u')
            {
                // "1 XY sub mH mI mW hH hI path" (u has more fields; the path is always last).
                string[] fields = record.Split(' ', record[0] == '1' ? 9 : 11);
                changes.Add(Change(root, workspace, fields[^1], fields[1], null));
            }
            else if (record[0] == '2')
            {
                // "2 XY sub mH mI mW hH hI Xscore path" followed by the original path as its own record.
                string[] fields = record.Split(' ', 10);
                string? original = index + 1 < records.Length ? records[++index] : null;
                changes.Add(Change(root, workspace, fields[^1], fields[1], original));
            }
            else if (record[0] == '?')
            {
                changes.Add(Change(root, workspace, record[2..], "??", null));
            }
        }

        Task<GitRun> branches = RunAsync(workspace, ["branch", "--format=%(refname:short)"], cancellationToken);
        Task<GitRun> remotes = RunAsync(workspace, ["remote"], cancellationToken);
        Task<GitRun> log = RunAsync(workspace, ["log", "-n", "15", "--format=%H%x1f%h%x1f%an%x1f%ar%x1f%s%x1e"], cancellationToken);
        await Task.WhenAll(branches, remotes, log);

        return new GitStatus(
            true, true, root, branch, upstream, ahead, behind,
            changes.OrderBy(change => change.Path, StringComparer.OrdinalIgnoreCase).ToArray(),
            Lines((await branches).Output),
            Lines((await remotes).Output),
            ParseLog((await log).Output));
    }

    public static async Task<string> GetDiffAsync(string workspace, string? path, bool staged, CancellationToken cancellationToken)
    {
        List<string> arguments = ["diff", "--no-color", "--no-ext-diff"];
        if (staged) arguments.Add("--cached");
        arguments.Add("--");
        if (string.IsNullOrWhiteSpace(path))
        {
            arguments.Add(".");
        }
        else
        {
            string fullPath = ResolveInside(workspace, path);
            arguments.Add(fullPath);
            if (!staged && File.Exists(fullPath) && !await IsTrackedAsync(workspace, fullPath, cancellationToken))
                return UntrackedDiff(workspace, fullPath);
        }

        GitRun diff = await RunAsync(workspace, arguments, cancellationToken);
        if (diff.ExitCode != 0) throw new InvalidOperationException(Trim(diff.Error, "git diff failed."));
        string text = diff.Output;
        return text.Length > MaxDiffChars ? text[..MaxDiffChars] + "\n… diff truncated" : text;
    }

    public static Task<GitOperationResult> StageAsync(string workspace, IReadOnlyList<string>? paths, CancellationToken cancellationToken) =>
        RunOperationAsync(workspace, ["add", "-A", "--", .. PathArguments(workspace, paths)], LocalTimeout, cancellationToken);

    public static async Task<GitOperationResult> UnstageAsync(string workspace, IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        string[] targets = PathArguments(workspace, paths);
        GitOperationResult result = await RunOperationAsync(workspace, ["restore", "--staged", "--", .. targets], LocalTimeout, cancellationToken);
        // A repository without commits has no HEAD to restore from.
        return result.Success ? result : await RunOperationAsync(workspace, ["rm", "-r", "--cached", "--quiet", "--", .. targets], LocalTimeout, cancellationToken);
    }

    /// <summary>Discards working-tree changes. Untracked files are deleted only when named explicitly.</summary>
    public static async Task<GitOperationResult> DiscardAsync(string workspace, IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        if (paths is null || paths.Count == 0) throw new ArgumentException("Choose the files to discard.");
        StringBuilder output = new();
        foreach (string path in paths)
        {
            string fullPath = ResolveInside(workspace, path);
            if (!await IsTrackedAsync(workspace, fullPath, cancellationToken))
            {
                if (File.Exists(fullPath)) File.Delete(fullPath);
                output.AppendLine($"Deleted untracked {path}");
                continue;
            }
            GitOperationResult result = await RunOperationAsync(workspace, ["restore", "--worktree", "--", fullPath], LocalTimeout, cancellationToken);
            if (!result.Success) return result;
            output.AppendLine($"Restored {path}");
        }
        return new GitOperationResult(true, output.ToString().Trim());
    }

    public static async Task<GitOperationResult> CommitAsync(string workspace, string message, bool stageAll, bool amend, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message) && !amend) throw new ArgumentException("Enter a commit message.");
        if (message.Length > 10_000) throw new ArgumentException("The commit message is too long.");
        if (stageAll)
        {
            GitOperationResult staged = await StageAsync(workspace, null, cancellationToken);
            if (!staged.Success) return staged;
        }
        List<string> arguments = ["commit"];
        if (amend) arguments.Add("--amend");
        if (string.IsNullOrWhiteSpace(message)) arguments.Add("--no-edit");
        else { arguments.Add("-m"); arguments.Add(message.Trim()); }
        return await RunOperationAsync(workspace, arguments, LocalTimeout, cancellationToken);
    }

    public static async Task<GitOperationResult> SwitchBranchAsync(string workspace, string name, bool create, CancellationToken cancellationToken)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0 || name.StartsWith('-')) throw new ArgumentException("Enter a valid branch name.");
        GitRun check = await RunAsync(workspace, ["check-ref-format", "--branch", name], cancellationToken);
        if (check.ExitCode != 0) throw new ArgumentException($"'{name}' is not a valid branch name.");
        return await RunOperationAsync(workspace, create ? ["switch", "-c", name] : ["switch", name], LocalTimeout, cancellationToken);
    }

    public static Task<GitOperationResult> FetchAsync(string workspace, CancellationToken cancellationToken) =>
        RunOperationAsync(workspace, ["fetch", "--all", "--prune"], NetworkTimeout, cancellationToken);

    public static Task<GitOperationResult> PullAsync(string workspace, CancellationToken cancellationToken) =>
        RunOperationAsync(workspace, ["pull", "--ff-only"], NetworkTimeout, cancellationToken);

    public static async Task<GitOperationResult> PushAsync(string workspace, CancellationToken cancellationToken)
    {
        GitStatus status = await GetStatusAsync(workspace, cancellationToken);
        if (!status.IsRepository) throw new InvalidOperationException(status.Message ?? "This workspace is not a git repository.");
        if (status.Upstream is not null) return await RunOperationAsync(workspace, ["push"], NetworkTimeout, cancellationToken);
        if (status.Branch is null) throw new InvalidOperationException("Switch to a branch before pushing.");
        string? remote = status.Remotes.Contains("origin") ? "origin" : status.Remotes.FirstOrDefault();
        if (remote is null) throw new InvalidOperationException("This repository has no remote to push to.");
        return await RunOperationAsync(workspace, ["push", "--set-upstream", remote, status.Branch], NetworkTimeout, cancellationToken);
    }

    public static Task<GitOperationResult> InitAsync(string workspace, CancellationToken cancellationToken) =>
        RunOperationAsync(workspace, ["init"], LocalTimeout, cancellationToken);

    /// <summary>Resolves a workspace-relative (or absolute) path and rejects anything outside the workspace.</summary>
    public static string ResolveInside(string workspace, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A file path is required.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        string fullPath = Path.GetFullPath(path, root);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.Equals(root, comparison) && !fullPath.StartsWith(root + Path.DirectorySeparatorChar, comparison))
            throw new ArgumentException($"'{path}' is outside the workspace.");
        return fullPath;
    }

    // ---- Helpers -------------------------------------------------------------

    private static GitStatus Empty(bool gitAvailable, string? message) =>
        new(false, gitAvailable, null, null, null, 0, 0, [], [], [], [], message);

    private static GitFileChange Change(string root, string workspace, string repoPath, string xy, string? original)
    {
        string full = Path.GetFullPath(Path.Combine(root, repoPath));
        string relative = Path.GetRelativePath(workspace, full).Replace('\\', '/');
        string? originalRelative = original is null ? null : Path.GetRelativePath(workspace, Path.GetFullPath(Path.Combine(root, original))).Replace('\\', '/');
        string index = xy.Length > 0 ? (xy[0] == '.' ? " " : xy[0].ToString()) : " ";
        string tree = xy.Length > 1 ? (xy[1] == '.' ? " " : xy[1].ToString()) : " ";
        return new GitFileChange(relative, index, tree, originalRelative);
    }

    private static string[] PathArguments(string workspace, IReadOnlyList<string>? paths) =>
        paths is null || paths.Count == 0 ? ["."] : paths.Select(path => ResolveInside(workspace, path)).ToArray();

    private static async Task<bool> IsTrackedAsync(string workspace, string fullPath, CancellationToken cancellationToken) =>
        (await RunAsync(workspace, ["ls-files", "--error-unmatch", "--", fullPath], cancellationToken)).ExitCode == 0;

    private static string UntrackedDiff(string workspace, string fullPath)
    {
        string relative = Path.GetRelativePath(workspace, fullPath).Replace('\\', '/');
        StringBuilder builder = new();
        builder.Append("diff --git a/").Append(relative).Append(" b/").AppendLine(relative);
        builder.AppendLine("new file (untracked)");
        builder.AppendLine("--- /dev/null");
        builder.Append("+++ b/").AppendLine(relative);
        try
        {
            if (new FileInfo(fullPath).Length > MaxDiffChars) return builder.AppendLine("@@ file too large to show @@").ToString();
            string[] lines = File.ReadAllLines(fullPath);
            builder.Append("@@ -0,0 +1,").Append(lines.Length).AppendLine(" @@");
            foreach (string line in lines) builder.Append('+').AppendLine(line);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            builder.AppendLine(exception.Message);
        }
        return builder.ToString();
    }

    private static IReadOnlyList<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IReadOnlyList<GitCommitSummary> ParseLog(string text) => text
        .Split('\x1e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(entry => entry.Split('\x1f'))
        .Where(fields => fields.Length == 5)
        .Select(fields => new GitCommitSummary(fields[0], fields[1], fields[2], fields[3], fields[4]))
        .ToArray();

    private static string Trim(string text, string fallback) => string.IsNullOrWhiteSpace(text) ? fallback : text.Trim();

    private static async Task<GitOperationResult> RunOperationAsync(string workspace, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        GitRun run = await RunAsync(workspace, arguments, cancellationToken, timeout);
        string output = string.Join('\n', new[] { run.Output.Trim(), run.Error.Trim() }.Where(text => text.Length > 0));
        return new GitOperationResult(run.ExitCode == 0, output.Length > 0 ? output : run.ExitCode == 0 ? "Done." : $"git exited with code {run.ExitCode}.");
    }

    private static async Task<GitRun> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        ProcessStartInfo startInfo = new("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // Never block on a credential or editor prompt: there is nobody at the server's terminal.
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "never";
        startInfo.Environment["GIT_EDITOR"] = "true";
        startInfo.Environment["GIT_PAGER"] = "cat";
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("core.quotepath=off");
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);

        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout ?? LocalTimeout);
        Process process;
        try { process = Process.Start(startInfo) ?? throw new InvalidOperationException("git did not start."); }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new GitRun(-1, string.Empty, "git is not installed on the server.");
        }

        using (process)
        {
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync(limit.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await process.WaitForExitAsync(limit.Token);
                return new GitRun(process.ExitCode, await output, await error);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                cancellationToken.ThrowIfCancellationRequested();
                return new GitRun(-2, string.Empty, $"git {arguments.FirstOrDefault()} did not finish within {(timeout ?? LocalTimeout).TotalSeconds:0} seconds.");
            }
        }
    }

    private sealed record GitRun(int ExitCode, string Output, string Error);
}
