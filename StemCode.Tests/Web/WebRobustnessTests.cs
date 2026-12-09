extern alias StemCodeWeb;

using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using StemCode.Application.Abstractions;
using StemCode.Sdk;
using StemCodeWeb::StemCode.Web;

namespace StemCode.Tests.Web;

public sealed class WebRobustnessTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "stemcode-web-robustness-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Conversations_AreStoredOnePerFile()
    {
        WebStateStore store = CreateStore();
        WebConversation first = await store.CreateConversationAsync(_directory, "First");
        WebConversation second = await store.CreateConversationAsync(_directory, "Second");

        string[] files = Directory.GetFiles(Path.Combine(_directory, "conversations"), "*.json");
        files.Select(Path.GetFileNameWithoutExtension).Should().BeEquivalentTo([first.Id.ToString("N"), second.Id.ToString("N")]);

        (await store.DeleteConversationAsync(first.Id)).Should().BeTrue();
        Directory.GetFiles(Path.Combine(_directory, "conversations"), "*.json").Should().ContainSingle();
        (await CreateStore().ListConversationsAsync()).Should().ContainSingle().Which.Title.Should().Be("Second");
    }

    [Fact]
    public async Task LegacySingleFileConversations_AreMigrated()
    {
        Directory.CreateDirectory(_directory);
        WebConversation legacy = new() { Title = "Legacy", Workspace = _directory };
        legacy.Events.Add(new WebEvent { Sequence = 1, Type = "message", Role = "user", Content = "Hello" });
        legacy.NextSequence = 2;
        await File.WriteAllTextAsync(Path.Combine(_directory, "conversations.json"),
            JsonSerializer.Serialize(new[] { legacy }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        WebStateStore store = CreateStore();

        (await store.GetConversationAsync(legacy.Id))!.Events.Should().ContainSingle(item => item.Content == "Hello");
        File.Exists(Path.Combine(_directory, "conversations.json")).Should().BeFalse();
        File.Exists(Path.Combine(_directory, "conversations.json.migrated")).Should().BeTrue();
        File.Exists(Path.Combine(_directory, "conversations", legacy.Id.ToString("N") + ".json")).Should().BeTrue();
    }

    [Fact]
    public async Task CorruptFiles_AreQuarantinedInsteadOfOverwritten()
    {
        WebStateStore store = CreateStore();
        WebConversation good = await store.CreateConversationAsync(_directory, "Good");
        string corrupt = Path.Combine(_directory, "conversations", Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(corrupt, "{ not json");
        await File.WriteAllTextAsync(Path.Combine(_directory, "prompts.json"), "[ broken");

        WebStateStore reloaded = CreateStore();

        (await reloaded.ListConversationsAsync()).Should().ContainSingle().Which.Id.Should().Be(good.Id);
        File.Exists(corrupt).Should().BeFalse();
        Directory.GetFiles(Path.Combine(_directory, "conversations"), "*.corrupt-*").Should().ContainSingle();
        Directory.GetFiles(_directory, "prompts.json.corrupt-*").Should().ContainSingle("a broken file is kept for recovery, not overwritten");
    }

    [Fact]
    public async Task Restart_SettlesWorkThatCannotContinue()
    {
        WebStateStore store = CreateStore();
        WebConversation waiting = await store.CreateConversationAsync(_directory, "Waiting");
        await store.AppendEventAsync(waiting.Id, "message", "assistant", "Partial answer", status: "streaming");
        await store.AppendEventAsync(waiting.Id, "interaction", null, "Allow shell?", "selection", "{}", "pending");
        await store.SetStatusAsync(waiting.Id, "waiting-input");
        WebConversation idle = await store.CreateConversationAsync(_directory, "Idle");
        await store.AppendEventAsync(idle.Id, "tool", null, "{}", "shell", status: "running");

        WebStateStore restarted = CreateStore();

        WebConversation recovered = (await restarted.GetConversationAsync(waiting.Id))!;
        recovered.Status.Should().Be("interrupted");
        recovered.Events.Should().NotContain(item => WebStateStore.InFlightEventStatuses.Contains(item.Status));
        recovered.Events.Single(item => item.Type == "message").Should().Match<WebEvent>(item => item.Content == "Partial answer" && item.Status == "complete");
        recovered.Events.Single(item => item.Type == "interaction").Result.Should().Be("Cancelled");
        recovered.Events.Last().Content.Should().Contain("restarted");
        (await restarted.GetConversationAsync(idle.Id))!.Events.Single().Status.Should().Be("cancelled");
    }

    [Theory]
    [InlineData("NotAProvider", "build", "on", "medium", null, "Unsupported provider")]
    [InlineData("OpenAi", "build", "maybe", "medium", null, "thinking mode")]
    [InlineData("OpenAi", "build", "on", "extreme", null, "reasoning")]
    [InlineData("OpenAi", "bad profile!", "on", "medium", null, "Profile names")]
    [InlineData("OpenAi", "build", "on", "medium", "ftp://example.com", "base URL")]
    [InlineData("OpenAiCompatible", "build", "on", "medium", null, "requires a base URL")]
    public async Task Settings_AreValidatedBeforeSaving(string provider, string profile, string thinking, string reasoning, string? baseUrl, string expected)
    {
        WebStateStore store = CreateStore();

        Func<Task> save = () => store.SaveSettingsAsync(new(provider, "model-1", "key", baseUrl, profile, thinking, reasoning, false, false, true));

        (await save.Should().ThrowAsync<ArgumentException>()).Which.Message.Should().ContainEquivalentOf(expected);
        (await store.GetPublicSettingsAsync()).OnboardingComplete.Should().BeFalse();
    }

    [Fact]
    public async Task Settings_NormalizeValuesAndKeepTransport()
    {
        WebStateStore store = CreateStore();
        PublicSettings saved = await store.SaveSettingsAsync(new("openai", " gpt-5 ", "key", " https://example.com/v1 ", "plan", "OFF", "High", false, false, true, null, "responses"));

        saved.Provider.Should().Be("OpenAi");
        saved.Model.Should().Be("gpt-5");
        saved.BaseUrl.Should().Be("https://example.com/v1");
        saved.ThinkingMode.Should().Be("off");
        saved.ReasoningEffort.Should().Be("high");
        saved.OpenAiTransport.Should().Be("Responses");
        saved.HasApiKey.Should().BeTrue();

        PublicSettings updated = await store.UpdateAgentPreferencesAsync(new("review", "low"));
        updated.Profile.Should().Be("review");
        updated.ReasoningEffort.Should().Be("low");
        (await CreateStore().GetPublicSettingsAsync()).Profile.Should().Be("review");
    }

    [Fact]
    public async Task AgentPreferences_RequireSetup()
    {
        Func<Task> update = () => CreateStore().UpdateAgentPreferencesAsync(new("plan", null));
        await update.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task SettleInFlightEvents_StopsSpinnersAndReportsDeletedConversations()
    {
        WebStateStore store = CreateStore();
        WebConversation conversation = await store.CreateConversationAsync(_directory, "Task");
        await store.AppendEventAsync(conversation.Id, "tool", null, "{}", "shell", status: "running");

        (await store.SettleInFlightEventsAsync(conversation.Id, "cancelled")).Should().BeTrue();
        (await store.GetConversationAsync(conversation.Id))!.Events.Single().Status.Should().Be("cancelled");
        (await store.SettleInFlightEventsAsync(Guid.NewGuid(), "cancelled")).Should().BeFalse();
    }

    [Fact]
    public async Task ConversationJson_IsCompactAndCamelCase()
    {
        WebStateStore store = CreateStore();
        WebConversation conversation = await store.CreateConversationAsync(_directory, "Task");
        await store.AppendEventAsync(conversation.Id, "message", "assistant", "line one\nline two");

        string json = System.Text.Encoding.UTF8.GetString((await store.GetConversationJsonAsync(conversation.Id))!);

        json.Should().NotContain("\n", "Server-Sent Events data must stay on one line").And.Contain("\"events\":");
        (await store.GetConversationJsonAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Theory]
    [InlineData("/exit")]
    [InlineData("/update now")]
    [InlineData("  /onboard")]
    [InlineData("/export html")]
    public void TerminalOnlyCommands_AreRejectedAndHidden(string command)
    {
        WebCommandPolicy.Reject(command).Should().Contain("not available in StemCode Web");
        string name = command.Trim().TrimStart('/').Split(' ')[0];
        WebCommandPolicy.Commands.Should().NotContain(item => item.CommandName == name);
    }

    [Fact]
    public void SupportedCommands_AreAccepted()
    {
        WebCommandPolicy.Reject("/help").Should().BeNull();
        WebCommandPolicy.Reject("/compact 4").Should().BeNull();
        WebCommandPolicy.Commands.Should().Contain(item => item.CommandName == "models");
    }

    [Fact]
    public void Attachments_AreValidated()
    {
        string small = Convert.ToBase64String("hello"u8.ToArray());
        AgentJobService.NormalizeAttachments([new("../../etc/notes.txt", "text/plain", small)])
            .Should().ContainSingle().Which.Should().Match<StemCode.Application.Models.ConversationAttachment>(item => item.Name == "notes.txt");

        Action tooMany = () => AgentJobService.NormalizeAttachments(Enumerable.Range(0, 11).Select(index => new WebAttachmentRequest($"f{index}.txt", "text/plain", small)).ToArray());
        Action badBase64 = () => AgentJobService.NormalizeAttachments([new("a.txt", "text/plain", "%%%")]);
        tooMany.Should().Throw<ArgumentException>();
        badBase64.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void LargeToolOutput_IsTruncated()
    {
        string output = AgentJobService.TruncateToolOutput(new string('x', 250_000));
        output.Length.Should().BeLessThan(201_000);
        output.Should().EndWith("more characters).");
        AgentJobService.TruncateToolOutput("short").Should().Be("short");
    }

    [Fact]
    public void Providers_ExposeTransportOnlyForOpenAiStyleApis()
    {
        IReadOnlyList<ProviderOption> options = WebProviders.Options();
        options.Single(option => option.Value == "OpenAi").SupportsTransport.Should().BeTrue();
        options.Single(option => option.Value == "Anthropic").SupportsTransport.Should().BeFalse();
        options.Single(option => option.Value == "Ollama").RequiresApiKey.Should().BeFalse();

        WebProviders.CreateProfile(new WebSettings { Provider = "OpenAi", OpenAiTransport = "Responses" })
            .OpenAiTransport.Should().Be(StemCode.Domain.Models.OpenAiTransport.Responses);
        WebProviders.CreateProfile(new WebSettings { Provider = "Anthropic", OpenAiTransport = "Responses" })
            .OpenAiTransport.Should().Be(StemCode.Domain.Models.OpenAiTransport.ChatCompletions);
    }

    [Fact]
    public void RuntimeFingerprint_TracksTransport()
    {
        WebSettings settings = new() { Provider = "OpenAi", OpenAiTransport = "ChatCompletions" };
        string original = AgentJobService.RuntimeFingerprint(settings, "key", _directory);
        settings.OpenAiTransport = "Responses";
        AgentJobService.RuntimeFingerprint(settings, "key", _directory).Should().NotBe(original);
    }

    [Fact]
    public void AgentProfiles_IncludeBuiltInsAndWorkspaceProfiles()
    {
        StemCodeAgentProfiles.List().Select(profile => profile.Name)
            .Should().Contain(["build", "plan", "review", "explore", "general"]);
        StemCodeAgentProfiles.List(_directory).Should().Contain(profile => profile.Name == "build");
    }

    [Fact]
    public void WorkspaceScope_OverridesProcessDirectory()
    {
        WorkspaceRootScope.CurrentOrProcessDirectory().Should().Be(Directory.GetCurrentDirectory());
        Directory.CreateDirectory(_directory);
        using (WorkspaceRootScope.Enter(_directory))
        {
            WorkspaceRootScope.CurrentOrProcessDirectory().Should().Be(Path.GetFullPath(_directory));
        }
        WorkspaceRootScope.CurrentOrProcessDirectory().Should().Be(Directory.GetCurrentDirectory());
    }

    [Fact]
    public void FileSearch_RanksNameMatchesAndSkipsBuildOutput()
    {
        string workspace = Path.Combine(_directory, "repo");
        foreach (string file in new[] { "src/app.js", "src/lib/apply.cs", "docs/readme-app.md", "node_modules/app/index.js", "bin/app.dll", ".git/app" })
        {
            string path = Path.Combine(workspace, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["STEMCODE_WORKSPACE_ROOTS"] = _directory })
            .Build();
        WorkspaceBrowser browser = new(configuration);

        browser.SearchFiles(workspace, "app").Should().Equal("src/app.js", "src/lib/apply.cs", "docs/readme-app.md");
        browser.SearchFiles(workspace, "lib/").Should().Equal("src/lib/apply.cs");
        browser.Invoking(item => item.SearchFiles(Path.GetTempPath(), "app")).Should().Throw<UnauthorizedAccessException>();
    }

    private WebStateStore CreateStore()
    {
        Directory.CreateDirectory(_directory);
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["STEMCODE_WEB_DATA"] = _directory })
            .Build();
        IDataProtectionProvider protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_directory, "keys")));
        return new WebStateStore(configuration, protection);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
