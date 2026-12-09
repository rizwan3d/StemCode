extern alias StemCodeWeb;

using System.Diagnostics;
using System.Text.Json.Nodes;
using FluentAssertions;
using StemCodeWeb::StemCode.Web;

namespace StemCode.Tests.Web;

public sealed class WebWorkspaceToolsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "stemcode-web-tools-tests", Guid.NewGuid().ToString("N"));

    public WebWorkspaceToolsTests() => Directory.CreateDirectory(_directory);

    // ---- Commands ----------------------------------------------------------------

    [Fact]
    public void CustomCommandsAndMcpPrompts_RunAsPrompts()
    {
        string commands = Path.Combine(_directory, ".stemcode", "commands");
        Directory.CreateDirectory(commands);
        File.WriteAllText(Path.Combine(commands, "ship-it.md"), "Ship $ARGUMENTS now.");

        WebCommandPolicy.RunsAsPrompt("/ship-it fast", _directory).Should().BeTrue();
        WebCommandPolicy.RunsAsPrompt("/mcp__github__review 12", _directory).Should().BeTrue();
        WebCommandPolicy.RunsAsPrompt("/help", _directory).Should().BeFalse();
        WebCommandPolicy.RunsAsPrompt("/mcp", _directory).Should().BeFalse();
        WebCommandPolicy.RunsAsPrompt("/unknown", _directory).Should().BeFalse();
    }

    [Fact]
    public void Commands_HaveCategories()
    {
        WebCommandPolicy.Category("autocommit").Should().Be("Git");
        WebCommandPolicy.Category("mcp").Should().Be("MCP & tools");
        WebCommandPolicy.Category("compact").Should().Be("Session");
    }

    // ---- Git ---------------------------------------------------------------------

    [Fact]
    public async Task Git_StatusStageCommitAndDiff()
    {
        if (!GitAvailable()) return;
        Git("init", "-q", "-b", "main");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "Test");
        Git("config", "core.autocrlf", "false");
        Directory.CreateDirectory(Path.Combine(_directory, "src"));
        File.WriteAllText(Path.Combine(_directory, "src", "a file.txt"), "one\n");

        GitStatus status = await WebGit.GetStatusAsync(_directory, CancellationToken.None);
        status.IsRepository.Should().BeTrue();
        status.Branch.Should().Be("main");
        status.Changes.Should().ContainSingle().Which.Should().Match<GitFileChange>(change => change.Path == "src/a file.txt" && change.Untracked);

        (await WebGit.GetDiffAsync(_directory, "src/a file.txt", false, CancellationToken.None)).Should().Contain("+one");

        (await WebGit.CommitAsync(_directory, "first", stageAll: true, amend: false, CancellationToken.None)).Success.Should().BeTrue();
        status = await WebGit.GetStatusAsync(_directory, CancellationToken.None);
        status.Changes.Should().BeEmpty();
        status.Log.Should().ContainSingle().Which.Subject.Should().Be("first");

        File.WriteAllText(Path.Combine(_directory, "src", "a file.txt"), "two\n");
        (await WebGit.StageAsync(_directory, ["src/a file.txt"], CancellationToken.None)).Success.Should().BeTrue();
        status = await WebGit.GetStatusAsync(_directory, CancellationToken.None);
        status.Changes.Should().ContainSingle().Which.Should().Match<GitFileChange>(change => change.Staged && change.Index == "M");
        (await WebGit.GetDiffAsync(_directory, "src/a file.txt", true, CancellationToken.None)).Should().Contain("-one").And.Contain("+two");

        (await WebGit.UnstageAsync(_directory, ["src/a file.txt"], CancellationToken.None)).Success.Should().BeTrue();
        (await WebGit.DiscardAsync(_directory, ["src/a file.txt"], CancellationToken.None)).Success.Should().BeTrue();
        File.ReadAllText(Path.Combine(_directory, "src", "a file.txt")).Should().Be("one\n");

        (await WebGit.SwitchBranchAsync(_directory, "feature/x", create: true, CancellationToken.None)).Success.Should().BeTrue();
        (await WebGit.GetStatusAsync(_directory, CancellationToken.None)).Branches.Should().Contain(["main", "feature/x"]);
    }

    [Fact]
    public async Task Git_NonRepositoryIsReported()
    {
        if (!GitAvailable()) return;
        string outside = Path.Combine(Path.GetPathRoot(_directory)!, "stemcode-no-repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        try
        {
            GitStatus status = await WebGit.GetStatusAsync(outside, CancellationToken.None);
            if (status.IsRepository) return; // the temp drive itself is inside a repository on this machine
            status.Message.Should().Contain("not a git repository");
        }
        finally { Directory.Delete(outside, true); }
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("..")]
    public void Git_PathsOutsideTheWorkspaceAreRejected(string path)
    {
        Action resolve = () => WebGit.ResolveInside(_directory, path);
        resolve.Should().Throw<ArgumentException>().WithMessage("*outside the workspace*");
    }

    [Fact]
    public async Task Git_BranchNamesAreValidated()
    {
        Func<Task> option = () => WebGit.SwitchBranchAsync(_directory, "--orphan", create: true, CancellationToken.None);
        await option.Should().ThrowAsync<ArgumentException>();
    }

    // ---- MCP ---------------------------------------------------------------------

    [Fact]
    public async Task Mcp_SaveKeepsOtherSettingsAndMasksSecrets()
    {
        string path = WebMcpConfig.WorkspaceConfigPath(_directory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "memory": { "lessonsEnabled": true }, "mcpServers": { "old": { "url": "https://old.example/mcp" } } }""");

        JsonObject config = new() { ["command"] = "npx", ["args"] = new JsonArray("-y", "pkg"), ["env"] = new JsonObject { ["TOKEN"] = "secret" }, ["cwd"] = "" };
        await WebMcpConfig.SaveAsync("ctx", path, WebMcpConfig.WorkspaceScope, config, null, CancellationToken.None);

        JsonObject root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["memory"]!["lessonsEnabled"]!.GetValue<bool>().Should().BeTrue();
        root["mcpServers"]!["old"].Should().NotBeNull();
        root["mcpServers"]!["ctx"]!["env"]!["TOKEN"]!.GetValue<string>().Should().Be("secret");
        root["mcpServers"]!["ctx"]!.AsObject().ContainsKey("cwd").Should().BeFalse("empty values are dropped");

        McpConfigListing listing = WebMcpConfig.List(_directory, Path.Combine(_directory, "user.json"));
        McpServerEntry entry = listing.Servers.Single(server => server.Name == "ctx");
        entry.Config["env"]!["TOKEN"]!.GetValue<string>().Should().Be(WebMcpConfig.KeepSecret);
        entry.Transport.Should().Be("stdio");

        // Saving the masked value back keeps the stored secret; renaming moves the entry.
        JsonObject edited = (JsonObject)entry.Config.DeepClone();
        edited["enabled"] = false;
        await WebMcpConfig.SaveAsync("ctx2", path, WebMcpConfig.WorkspaceScope, edited, "ctx", CancellationToken.None);
        root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        root["mcpServers"]!["ctx"].Should().BeNull();
        root["mcpServers"]!["ctx2"]!["env"]!["TOKEN"]!.GetValue<string>().Should().Be("secret");
        WebMcpConfig.List(_directory, Path.Combine(_directory, "user.json")).Servers.Single(server => server.Name == "ctx2").Enabled.Should().BeFalse();

        (await WebMcpConfig.DeleteAsync("ctx2", path, CancellationToken.None)).Should().BeTrue();
        (await WebMcpConfig.DeleteAsync("ctx2", path, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public void Mcp_WorkspaceEntriesOverrideUserEntries()
    {
        string user = Path.Combine(_directory, "user.json");
        File.WriteAllText(user, """{ "mcpServers": { "shared": { "command": "a" } } }""");
        string workspace = WebMcpConfig.WorkspaceConfigPath(_directory);
        Directory.CreateDirectory(Path.GetDirectoryName(workspace)!);
        File.WriteAllText(workspace, """{ "mcpServers": { "shared": { "url": "https://x.example" } } }""");

        McpConfigListing listing = WebMcpConfig.List(_directory, user);
        listing.Servers.Should().HaveCount(2);
        listing.Servers.Single(server => server.Scope == WebMcpConfig.UserScope).Overridden.Should().BeTrue();
        listing.Servers.Single(server => server.Scope == WebMcpConfig.WorkspaceScope).Transport.Should().Be("http");
    }

    [Theory]
    [InlineData("""{ }""", "either a command")]
    [InlineData("""{ "command": "a", "url": "https://x" }""", "either a command")]
    [InlineData("""{ "url": "file:///etc/passwd" }""", "http or https")]
    [InlineData("""{ "command": "a", "shell": true }""", "Unknown MCP server setting")]
    [InlineData("""{ "command": "a", "args": "not-a-list" }""", "not valid")]
    public void Mcp_InvalidDefinitionsAreRejected(string json, string message)
    {
        Action normalize = () => WebMcpConfig.Normalize(JsonNode.Parse(json)!.AsObject());
        normalize.Should().Throw<ArgumentException>().WithMessage($"*{message}*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("../evil")]
    public void Mcp_InvalidNamesAreRejected(string name)
    {
        Action validate = () => WebMcpConfig.ValidateName(name);
        validate.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Mcp_InvalidJsonFileIsNotOverwritten()
    {
        string path = Path.Combine(_directory, "broken.json");
        File.WriteAllText(path, "{ not json");
        Func<Task> save = () => WebMcpConfig.SaveAsync("x", path, WebMcpConfig.UserScope, new JsonObject { ["command"] = "a" }, null, CancellationToken.None);
        await save.Should().ThrowAsync<InvalidOperationException>();
        File.ReadAllText(path).Should().Be("{ not json");
    }

    // ---- Helpers -------------------------------------------------------------------

    private static bool GitAvailable()
    {
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo("git", "--version") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            process?.WaitForExit(10_000);
            return process?.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private void Git(params string[] arguments)
    {
        ProcessStartInfo info = new("git") { WorkingDirectory = _directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using Process process = Process.Start(info)!;
        process.WaitForExit(30_000);
        process.ExitCode.Should().Be(0, process.StandardError.ReadToEnd());
    }

    public void Dispose()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_directory, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
