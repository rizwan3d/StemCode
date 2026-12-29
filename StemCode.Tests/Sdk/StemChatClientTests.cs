using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.AI;
using StemCode.Sdk;

namespace StemCode.Tests.Sdk;

public sealed class StemChatClientTests
{
    [Fact]
    public async Task UseChatClient_Should_DriveTurns_WithoutAnyProviderConfiguration()
    {
        FakeChatClient chat = new((messages, _) => Reply("hi from chat client"));
        IStemAgent agent = StemCodeClient.CreateBuilder()
            .UseChatClient(chat)
            .UseInMemoryStorage()
            .WithWorkspace(Path.GetTempPath())
            .WithSystemPrompt("be terse")
            .BuildAgent();

        StemResponse response = await agent.RunAsync("hello");

        response.Text.Should().Be("hi from chat client");
        ChatOptions options = chat.Calls.Last(call => call.Messages.Any(m => m.Text == "hello")).Options!;
        options.ModelId.Should().Be("fake-model");
        IList<ChatMessage> sent = chat.Calls.Last(call => call.Messages.Any(m => m.Text == "hello")).Messages;
        sent[0].Role.Should().Be(ChatRole.System);
        sent[0].Text.Should().Be("be terse");
        sent.Should().Contain(m => m.Role == ChatRole.User && m.Text == "hello");
    }

    [Fact]
    public async Task UseChatClient_Should_RoundTripToolCalls()
    {
        ProbeTool tool = new();
        FakeChatClient chat = new((messages, _) =>
        {
            FunctionResultContent? result = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().LastOrDefault();
            return result is null
                ? new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "sdk_probe", new Dictionary<string, object?>())]))
                : Reply("tool said " + result.Result);
        });
        IStemAgent agent = StemCodeClient.CreateBuilder()
            .UseChatClient(chat, "chosen-model")
            .UseInMemoryStorage()
            .WithWorkspace(Path.GetTempPath())
            .UseProfile(ProbeTool.Profile)
            .AddTool(tool)
            .AutoApproveTools()
            .BuildAgent();

        StemResponse response = await agent.RunAsync("use the probe");

        tool.Executions.Should().Be(1);
        response.Text.Should().StartWith("tool said").And.Contain("42");
        chat.Calls[^1].Options!.ModelId.Should().Be("chosen-model");
        chat.Calls.Should().Contain(call => call.Options!.Tools!.Any(t => t.Name == "sdk_probe"));
        chat.Calls[^1].Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .Should().ContainSingle(call => call.CallId == "call-1" && call.Name == "sdk_probe");
    }

    [Fact]
    public async Task UseChatClient_Should_StreamTextAndCarryReasoning()
    {
        FakeChatClient chat = new((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("thinking it over"),
            new TextContent("streamed answer")
        ]))
        {
            Usage = new UsageDetails { InputTokenCount = 11, OutputTokenCount = 4, TotalTokenCount = 15 }
        });
        await using StemCodeClient client = StemCodeClient.CreateBuilder()
            .UseChatClient(chat)
            .UseInMemoryStorage()
            .WithWorkspace(Path.GetTempPath())
            .WithThinkingEnabled(true)
            .Build();
        List<string> chunks = [];
        List<string> reasoning = [];
        client.AssistantMessageChunkReceived += (_, e) => chunks.Add(e.Text);
        client.ReasoningReceived += (_, e) => reasoning.Add(e.ReasoningText);
        await client.InitializeAsync();

        StemCode.Application.Models.ConversationTurnResult result = await client.RunTurnAsync("go");

        result.ResponseText.Should().Be("streamed answer");
        reasoning.Should().Contain("thinking it over");
        string.Concat(chunks).Should().Contain("streamed answer");
        result.Metrics.Should().NotBeNull();
    }

    [Fact]
    public async Task AgentResponse_Should_CarryStreamedReasoning()
    {
        FakeChatClient chat = new((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("weighing options"),
            new TextContent("answer")
        ])));
        IStemAgent agent = StemCodeClient.CreateBuilder()
            .UseChatClient(chat)
            .UseInMemoryStorage()
            .WithWorkspace(Path.GetTempPath())
            .WithThinkingEnabled(true)
            .BuildAgent();

        StemResponse response = await agent.RunAsync("go");

        response.Text.Should().Be("answer");
        response.Reasoning.Should().Be("weighing options");
    }

    [Fact]
    public async Task ModelMiddleware_Should_WrapTheChatClient()
    {
        FakeChatClient chat = new((_, _) => Reply("from chat"));
        int seen = 0;
        IStemAgent agent = StemCodeClient.CreateBuilder()
            .UseChatClient(chat)
            .UseInMemoryStorage()
            .WithWorkspace(Path.GetTempPath())
            .UseModelMiddleware(async (context, next) =>
            {
                Interlocked.Increment(ref seen);
                return await next(context);
            })
            .BuildAgent();

        (await agent.RunAsync("x")).Text.Should().Be("from chat");
        seen.Should().BeGreaterThan(0);
    }

    [Fact]
    public void ChoosingAnotherProvider_Should_ReplaceTheChatClient()
    {
        FakeChatClient chat = new((_, _) => Reply("unused"));
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder().UseChatClient(chat).UseOllama();

        System.Reflection.FieldInfo field = typeof(StemCodeClientBuilder).GetField(
            "_chatClient",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        field.GetValue(builder).Should().BeNull();
    }

    private static ChatResponse Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private sealed class FakeChatClient(Func<IList<ChatMessage>, ChatOptions?, ChatResponse> reply) : IChatClient
    {
        private readonly List<(IList<ChatMessage> Messages, ChatOptions? Options)> _calls = [];

        public IReadOnlyList<(IList<ChatMessage> Messages, ChatOptions? Options)> Calls
        {
            get { lock (_calls) { return _calls.ToArray(); } }
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            List<ChatMessage> list = [.. messages];
            lock (_calls)
            {
                _calls.Add((list, options));
            }

            return Task.FromResult(reply(list, options));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ChatResponse response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (ChatResponseUpdate update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            return serviceType == typeof(ChatClientMetadata)
                ? new ChatClientMetadata("fake", defaultModelId: "fake-model")
                : null;
        }

        public void Dispose()
        {
        }
    }
}
