extern alias StemCodeWeb;

using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using StemCodeWeb::StemCode.Web;

namespace StemCode.Tests.Web;

public sealed class WebFeatureTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "stemcode-web-feature-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Folders_PersistAndDeletingAFolderKeepsItsConversations()
    {
        WebStateStore store = CreateStore();
        WebFolder folder = await store.CreateFolderAsync("  Backend  ");
        WebConversation conversation = await store.CreateConversationAsync(_directory, "API work");
        await store.UpdateConversationAsync(conversation.Id, new(null, null, null, FolderId: folder.Id.ToString()));

        WebStateStore reloaded = CreateStore();
        (await reloaded.ListFoldersAsync()).Should().ContainSingle(item => item.Name == "Backend");
        (await reloaded.ListConversationsAsync()).Should().ContainSingle().Which.FolderId.Should().Be(folder.Id);

        (await reloaded.DeleteFolderAsync(folder.Id)).Should().BeTrue();
        ConversationSummary kept = (await reloaded.ListConversationsAsync()).Should().ContainSingle().Subject;
        kept.FolderId.Should().BeNull();
    }

    [Fact]
    public async Task MovingToAnUnknownFolder_IsRejected()
    {
        WebStateStore store = CreateStore();
        WebConversation conversation = await store.CreateConversationAsync(_directory, "Task");

        Func<Task> act = () => store.UpdateConversationAsync(conversation.Id, new(null, null, null, FolderId: Guid.NewGuid().ToString()));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Tags_AreNormalizedCountedAndFilterSearch()
    {
        WebStateStore store = CreateStore();
        WebConversation first = await store.CreateConversationAsync(_directory, "First");
        WebConversation second = await store.CreateConversationAsync(_directory, "Second");
        await store.UpdateConversationAsync(first.Id, new(null, null, null, Tags: ["#Bug Fix", "backend", "BACKEND"]));
        await store.UpdateConversationAsync(second.Id, new(null, null, null, Tags: ["backend"]));

        (await store.GetConversationAsync(first.Id))!.Tags.Should().Equal("bug-fix", "backend");
        (await store.ListTagsAsync()).Should().BeEquivalentTo([new TagSummary("backend", 2), new TagSummary("bug-fix", 1)]);
        (await store.ListConversationsAsync("tag:bug-fix")).Should().ContainSingle().Which.Id.Should().Be(first.Id);
        (await store.ListConversationsAsync("tag:backend Second")).Should().ContainSingle().Which.Id.Should().Be(second.Id);
    }

    [Fact]
    public async Task Prompts_RequireUniqueValidCommands()
    {
        WebStateStore store = CreateStore();
        WebPrompt prompt = await store.SavePromptAsync(null, new("/Review-PR", "", "Review {{workspace}}"));
        prompt.Command.Should().Be("review-pr");
        prompt.Title.Should().Be("review-pr");

        Func<Task> duplicate = () => store.SavePromptAsync(null, new("review-pr", "Again", "Text"));
        Func<Task> invalid = () => store.SavePromptAsync(null, new("has space", "Bad", "Text"));
        await duplicate.Should().ThrowAsync<ArgumentException>();
        await invalid.Should().ThrowAsync<ArgumentException>();

        await store.SavePromptAsync(prompt.Id, new("review-pr", "Review a PR", "Updated"));
        WebPrompt reloaded = (await CreateStore().ListPromptsAsync()).Should().ContainSingle().Subject;
        reloaded.Title.Should().Be("Review a PR");
        reloaded.Content.Should().Be("Updated");
        (await store.DeletePromptAsync(prompt.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Rating_AppliesOnlyToAssistantMessages()
    {
        WebStateStore store = CreateStore();
        WebConversation conversation = await store.CreateConversationAsync(_directory, "Task");
        WebEvent user = await store.AppendEventAsync(conversation.Id, "message", "user", "Do it");
        WebEvent assistant = await store.AppendEventAsync(conversation.Id, "message", "assistant", "Done");

        WebEvent rated = await store.RateEventAsync(conversation.Id, assistant.Sequence, new(-1, "  Wrong file  "));
        rated.Rating.Should().Be(-1);
        rated.Feedback.Should().Be("Wrong file");

        Func<Task> rateUser = () => store.RateEventAsync(conversation.Id, user.Sequence, new(1, null));
        Func<Task> badValue = () => store.RateEventAsync(conversation.Id, assistant.Sequence, new(5, null));
        await rateUser.Should().ThrowAsync<ArgumentException>();
        await badValue.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task LastUserPrompt_SkipsSlashCommands()
    {
        WebStateStore store = CreateStore();
        WebConversation conversation = await store.CreateConversationAsync(_directory, "Task");
        await store.AppendEventAsync(conversation.Id, "message", "user", "Fix the tests");
        await store.AppendEventAsync(conversation.Id, "message", "user", "/status", name: "command");

        (await store.GetLastUserPromptAsync(conversation.Id)).Should().Be("Fix the tests");
    }

    [Fact]
    public async Task Import_CopiesTranscriptWithoutSessionAndSettlesInFlightEvents()
    {
        WebStateStore store = CreateStore();
        WebConversation source = await store.CreateConversationAsync(_directory, "Original");
        await store.AppendEventAsync(source.Id, "message", "user", "Hello");
        await store.AppendEventAsync(source.Id, "tool", null, "{}", "shell", status: "running");
        await store.SetStatusAsync(source.Id, "idle", "session-123");

        WebConversation clone = await store.ImportConversationAsync((await store.GetConversationAsync(source.Id))!, _directory, " (copy)");

        clone.Id.Should().NotBe(source.Id);
        clone.Title.Should().Be("Original (copy)");
        clone.SessionId.Should().BeNull();
        clone.Status.Should().Be("idle");
        clone.Events.Select(item => item.Sequence).Should().Equal(1, 2);
        clone.Events[1].Status.Should().Be("cancelled");
    }

    [Fact]
    public async Task CustomInstructions_ArePersistedWithSettings()
    {
        WebStateStore store = CreateStore();
        await store.SaveSettingsAsync(new("OpenAi", "gpt-5", null, null, "build", "on", "medium", false, false, true, "  Prefer small diffs.  "));

        (await CreateStore().GetPublicSettingsAsync()).CustomInstructions.Should().Be("Prefer small diffs.");
    }

    [Fact]
    public void Instructions_AreSentOnceAndAgainOnlyWhenChanged()
    {
        string instructions = AgentJobService.ComposeInstructions("Global rule.", " Task rule. ");
        instructions.Should().Contain("Global rule.").And.Contain("Task rule.");

        string first = AgentJobService.ApplyInstructions("Do the work", instructions, null);
        first.Should().StartWith("<user-instructions>").And.Contain("Task rule.").And.EndWith("Do the work");

        AgentJobService.ApplyInstructions("Next", instructions, instructions).Should().Be("Next");
        AgentJobService.ApplyInstructions("Next", string.Empty, null).Should().Be("Next");
        AgentJobService.ApplyInstructions("Next", string.Empty, instructions).Should().Contain("no longer apply").And.EndWith("Next");
    }

    [Fact]
    public void RuntimeFingerprint_IgnoresTimestampsAndInstructionsButTracksCredentials()
    {
        WebSettings settings = new() { Provider = "OpenAi", Model = "gpt-5", CustomInstructions = "A" };
        string original = AgentJobService.RuntimeFingerprint(settings, "key-1", _directory);

        settings.UpdatedAt = settings.UpdatedAt.AddMinutes(5);
        settings.CustomInstructions = "B";
        AgentJobService.RuntimeFingerprint(settings, "key-1", _directory).Should().Be(original,
            "model discovery bumps UpdatedAt on every session start and must not force a new runtime");

        AgentJobService.RuntimeFingerprint(settings, "key-2", _directory).Should().NotBe(original);
        settings.Model = "gpt-5-mini";
        AgentJobService.RuntimeFingerprint(settings, "key-1", _directory).Should().NotBe(original);
    }

    [Fact]
    public async Task MarkdownExport_IncludesMessagesToolsAndSafeFences()
    {
        WebStateStore store = CreateStore();
        WebConversation conversation = await store.CreateConversationAsync(_directory, "Export me");
        await store.AppendEventAsync(conversation.Id, "message", "user", "Run it");
        WebEvent tool = await store.AppendEventAsync(conversation.Id, "tool", null, "{\"cmd\":\"ls\"}", "shell");
        await store.UpdateEventAsync(conversation.Id, tool.Sequence, item => { item.Result = "a```b"; return item; });
        await store.AppendEventAsync(conversation.Id, "message", "assistant", "All done");

        string markdown = ConversationExporter.ToMarkdown((await store.GetConversationAsync(conversation.Id))!);

        markdown.Should().StartWith("# Export me").And.Contain("## You").And.Contain("## StemCode").And.Contain("Tool: shell");
        markdown.Should().Contain("````text", "a fence longer than the content's backtick run keeps the block intact");
        ConversationExporter.ToText((await store.GetConversationAsync(conversation.Id))!).Should().Contain("StemCode:").And.NotContain("shell");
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
