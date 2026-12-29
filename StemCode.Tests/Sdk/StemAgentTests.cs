using System.Text.Json.Serialization;
using FluentAssertions;
using StemCode.Sdk;

namespace StemCode.Tests.Sdk;

public sealed class StemAgentTests
{
    [Fact]
    public async Task RunAsync_Should_Answer_WithoutSession()
    {
        FakeProviderClient provider = new();
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent("coder");

        StemResponse response = await agent.RunAsync("hello");

        response.Text.Should().Be("echo:hello");
        response.AgentId.Should().Be(agent.Id);
        response.SessionId.Should().NotBeNullOrWhiteSpace();
        agent.Name.Should().Be("coder");
    }

    [Fact]
    public async Task Session_Should_CarryHistory_AndStayIsolatedFromOtherSessions()
    {
        FakeProviderClient provider = new();
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent();
        await using StemSession first = await agent.CreateSessionAsync();
        await using StemSession second = await agent.CreateSessionAsync();

        await agent.RunAsync("alpha", first);
        await agent.RunAsync("beta", second);
        await agent.RunAsync("gamma", first);

        first.Id.Should().NotBe(second.Id);
        string[] firstHistory = provider.Requests[^1].Messages.Select(m => m.Content ?? string.Empty).ToArray();
        firstHistory.Should().Contain(content => content.Contains("alpha"));
        firstHistory.Should().NotContain(content => content.Contains("beta"));
        ((StemCodeAgentSession)first).TurnCount.Should().Be(2);
        ((StemCodeAgentSession)second).TurnCount.Should().Be(1);
    }

    [Fact]
    public async Task Sessions_Should_RunConcurrently()
    {
        TaskCompletionSource bothStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        FakeProviderClient provider = new(request =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                bothStarted.TrySetResult();
            }

            bothStarted.Task.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("both sessions should be in flight together");
            return "ok:" + FakeProviderClient.LastUserText(request);
        });
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent();
        await using StemSession a = await agent.CreateSessionAsync();
        await using StemSession b = await agent.CreateSessionAsync();

        StemResponse[] responses = await Task.WhenAll(agent.RunAsync("one", a), agent.RunAsync("two", b));

        responses.Select(r => r.Text).Should().BeEquivalentTo(["ok:one", "ok:two"]);
    }

    [Fact]
    public async Task RunOptions_Should_ApplyInstructionsAndStreamText()
    {
        FakeProviderClient provider = new();
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent();
        List<string> chunks = [];

        StemResponse response = await agent.RunAsync(new StemRequest("task")
        {
            Options = new StemRunOptions
            {
                AdditionalInstructions = "Be brief.",
                OnAssistantText = chunks.Add
            }
        });

        FakeProviderClient.LastUserText(provider.Requests[^1]).Should().Contain("task").And.Contain("Be brief.");
        chunks.Should().NotBeEmpty();
        response.Usage.Should().NotBeNull();
    }

    [Fact]
    public async Task TypedOutput_Should_Deserialize_AfterCorrection()
    {
        int calls = 0;
        FakeProviderClient provider = new(_ => ++calls == 1
            ? "not json"
            : "```json\n{\"name\":\"widget\",\"count\":3}\n```");
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent();

        StemResponse<Item> result = await agent.RunAsync(
            new StemRequest("make an item"),
            AgentTestJsonContext.Default.Item);

        result.Value.Should().Be(new Item("widget", 3));
        result.Response.Text.Should().Be("{\"name\":\"widget\",\"count\":3}");
        calls.Should().Be(2);
        FakeProviderClient.LastUserText(provider.Requests[0]).Should().Contain("JSON Schema");
    }

    [Fact]
    public async Task TypedOutput_Should_Throw_WhenAttemptsAreExhausted()
    {
        FakeProviderClient provider = new(_ => "still not json");
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider).BuildAgent();

        Func<Task> act = () => agent.RunAsync(
            new StemRequest("make an item") { Options = new StemRunOptions { MaxStructuredOutputAttempts = 2 } },
            AgentTestJsonContext.Default.Item);

        await act.Should().ThrowAsync<StemStructuredOutputException>();
        provider.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task CustomAgent_Should_PlugIntoTheSameContract()
    {
        IStemAgent agent = new UpperCaseAgent();
        await using StemSession session = await agent.CreateSessionAsync();

        StemResponse response = await agent.RunAsync("shout", session);
        StemResponse<Item> typed = await agent.RunAsync(new StemRequest("{\"name\":\"a\",\"count\":1}"), AgentTestJsonContext.Default.Item);

        response.Text.Should().Be("SHOUT");
        response.SessionId.Should().Be(session.Id);
        ((UpperCaseAgent.Session)session).Count.Should().Be(1);
        typed.Value.Should().Be(new Item("A", 1));
    }

    [Fact]
    public async Task RunAsync_Should_Reject_SessionsFromAnotherAgent()
    {
        IStemAgent first = new UpperCaseAgent();
        IStemAgent second = new UpperCaseAgent();
        await using StemSession session = await first.CreateSessionAsync();

        Func<Task> act = () => second.RunAsync("x", session);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    internal sealed class UpperCaseAgent : StemAgentBase
    {
        public UpperCaseAgent() : base("upper")
        {
        }

        public override ValueTask<StemSession> CreateSessionAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<StemSession>(new Session(Guid.NewGuid().ToString("N"), Id));
        }

        protected override Task<StemResponse> RunCoreAsync(StemRequest request, StemSession session, CancellationToken cancellationToken)
        {
            ((Session)session).Count++;
            string text = request.Options?.ResponseSchema is null
                ? request.Prompt.ToUpperInvariant()
                : request.Prompt.Replace("\"a\"", "\"A\"");
            return Task.FromResult(new StemResponse(text));
        }

        public sealed class Session(string id, string agentId) : StemSession(id, agentId)
        {
            public int Count { get; set; }
        }
    }
}

public sealed record Item(string Name, int Count);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Item))]
internal sealed partial class AgentTestJsonContext : JsonSerializerContext;
