using FluentAssertions;
using StemCode.Sdk;

namespace StemCode.Tests.Sdk;

public sealed class StemSessionPersistenceTests
{
    [Fact]
    public async Task Serialize_Should_RoundTripConversation_IntoAnotherAgentInstance()
    {
        FakeProviderClient provider = new();
        StemCodeClientBuilder builder = SdkTestHarness.CreateBuilder(provider);
        IStemAgent original = builder.BuildAgent();
        await using StemSession session = await original.CreateSessionAsync();
        session.Metadata["user"] = "u-1";
        await original.RunAsync("remember the word kiwi", session);

        string serialized = await original.SerializeSessionAsync(session);
        IStemAgent restoredAgent = builder.BuildAgent();
        await using StemSession restored = await restoredAgent.DeserializeSessionAsync(serialized);
        await restoredAgent.RunAsync("what was the word?", restored);

        restored.Id.Should().Be(session.Id);
        restored.AgentId.Should().Be(restoredAgent.Id);
        restored.Metadata.Should().Contain("user", "u-1");
        provider.Requests[^1].Messages.Should().Contain(m => (m.Content ?? "").Contains("kiwi"));
        ((StemCodeAgentSession)restored).TurnCount.Should().Be(2);
    }

    [Fact]
    public async Task Clone_Should_ForkIndependentSession()
    {
        FakeProviderClient provider = new();
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent();
        await using StemSession session = await agent.CreateSessionAsync();
        await agent.RunAsync("shared start", session);

        await using StemSession clone = await agent.CloneSessionAsync(session);
        await agent.RunAsync("clone only", clone);
        await agent.RunAsync("original only", session);

        clone.Id.Should().NotBe(session.Id);
        ((StemCodeAgentSession)clone).TurnCount.Should().Be(2);
        ((StemCodeAgentSession)session).TurnCount.Should().Be(2);
        provider.Requests[^1].Messages.Should().Contain(m => (m.Content ?? "").Contains("shared start"));
        provider.Requests[^1].Messages.Should().NotContain(m => (m.Content ?? "").Contains("clone only"));
    }

    [Fact]
    public async Task Stores_Should_SaveLoadListAndDelete()
    {
        string directory = Path.Combine(Path.GetTempPath(), "stem-sessions-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (IStemSessionStore store in new IStemSessionStore[] { new InMemoryStemSessionStore(), new FileStemSessionStore(directory) })
            {
                FakeProviderClient provider = new();
                IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent();
                await using StemSession session = await agent.CreateSessionAsync();
                await agent.RunAsync("persist me", session);

                await agent.SaveSessionAsync(session, store);
                (await store.ListAsync()).Should().Equal(session.Id);
                await using StemSession? loaded = await agent.LoadSessionAsync(session.Id, store);
                loaded.Should().NotBeNull();
                ((StemCodeAgentSession)loaded!).TurnCount.Should().Be(1);

                (await store.DeleteAsync(session.Id)).Should().BeTrue();
                (await agent.LoadSessionAsync(session.Id, store)).Should().BeNull();
            }
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FileStore_Should_RejectPathTraversalIds()
    {
        FileStemSessionStore store = new(Path.GetTempPath());

        Func<Task> act = async () => await store.SaveAsync("../escape", "{}");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task Deserialize_Should_RejectSessionsFromAnotherAgentType()
    {
        FakeProviderClient provider = new();
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent();
        await using StemSession session = await agent.CreateSessionAsync();
        string serialized = await agent.SerializeSessionAsync(session);

        Func<Task> act = async () => await new StemAgentTests.UpperCaseAgent().DeserializeSessionAsync(serialized);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task CustomAgent_WithoutRestore_Should_ReportNotSupported()
    {
        StemAgentTests.UpperCaseAgent agent = new();
        await using StemSession session = await agent.CreateSessionAsync();
        string serialized = await agent.SerializeSessionAsync(session);

        Func<Task> act = async () => await agent.DeserializeSessionAsync(serialized);

        await act.Should().ThrowAsync<NotSupportedException>();
    }
}
