extern alias StemCodeWeb;

using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using StemCodeWeb::StemCode.Web;

namespace StemCode.Tests.Web;

public sealed class WebStateStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "stemcode-web-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ConversationMetadata_IsPersistedAndArchivedItemsAreHiddenByDefault()
    {
        WebStateStore store = CreateStore();
        WebConversation conversation = await store.CreateConversationAsync(_directory, "Important task");

        await store.UpdateConversationAsync(conversation.Id, new(null, true, null));
        (await store.ListConversationsAsync()).Should().ContainSingle(item => item.Pinned);

        await store.UpdateConversationAsync(conversation.Id, new(null, null, true));
        (await store.ListConversationsAsync()).Should().BeEmpty();

        WebStateStore reloaded = CreateStore();
        ConversationSummary archived = (await reloaded.ListConversationsAsync(includeArchived: true)).Should().ContainSingle().Subject;
        archived.Archived.Should().BeTrue();
        archived.Pinned.Should().BeFalse("archiving removes a conversation from the pinned group");
    }

    [Fact]
    public async Task Search_MatchesMessageContentAndReturnsACompactSnippet()
    {
        WebStateStore store = CreateStore();
        WebConversation first = await store.CreateConversationAsync(_directory, "Build task");
        await store.AppendEventAsync(first.Id, "message", "assistant", "The deployment pipeline uses a canary release before production.");
        await store.CreateConversationAsync(_directory, "Unrelated task");

        ConversationSummary result = (await store.ListConversationsAsync("canary production")).Should().ContainSingle().Subject;

        result.Id.Should().Be(first.Id);
        result.Snippet.Should().Contain("canary release");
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
