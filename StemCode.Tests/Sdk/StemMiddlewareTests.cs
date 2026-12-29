using FluentAssertions;
using StemCode.Application.Models;
using StemCode.Sdk;

namespace StemCode.Tests.Sdk;

public sealed class StemMiddlewareTests
{
    [Fact]
    public async Task AgentAndResponseMiddleware_Should_RunInOrder()
    {
        FakeProviderClient provider = new();
        List<string> trace = [];
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider)
            .UseAgentMiddleware(async (context, next) =>
            {
                trace.Add("outer:before");
                context.Request = context.Request with { Prompt = context.Request.Prompt + " (rewritten)" };
                StemResponse response = await next(context);
                trace.Add("outer:after");
                return response;
            })
            .UseAgentMiddleware(async (context, next) =>
            {
                trace.Add("inner:before");
                StemResponse response = await next(context);
                trace.Add("inner:after");
                return response;
            })
            .UseResponseMiddleware((_, response) => ValueTask.FromResult(response with { Text = response.Text.ToUpperInvariant() }))
            .UseResponseMiddleware((_, response) => ValueTask.FromResult(response with { Text = response.Text + "!" }))
            .BuildAgent();

        StemResponse result = await agent.RunAsync("hi");

        trace.Should().Equal("outer:before", "inner:before", "inner:after", "outer:after");
        result.Text.Should().Be("ECHO:HI (REWRITTEN)!");
    }

    [Fact]
    public async Task AgentMiddleware_Should_ShortCircuit()
    {
        FakeProviderClient provider = new();
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider)
            .UseAgentMiddleware((_, _) => Task.FromResult(new StemResponse("cached")))
            .BuildAgent();

        (await agent.RunAsync("anything")).Text.Should().Be("cached");
        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ModelMiddleware_Should_RewriteRequests_AndParseResponses()
    {
        FakeProviderClient provider = new();
        List<string?> seen = [];
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider)
            .UseModelMiddleware(async (context, next) =>
            {
                context.Request = context.Request with { SystemPrompt = "injected-system" };
                ConversationProviderPayload payload = await next(context);
                seen.Add(context.ParseResponse(payload).AssistantMessage);
                return payload;
            })
            .BuildAgent();

        await agent.RunAsync("ping");

        provider.Requests.Should().Contain(request => request.SystemPrompt == "injected-system");
        seen.Should().Contain("echo:ping");
    }

    [Fact]
    public async Task ModelMiddleware_Should_ShortCircuitTheProvider()
    {
        FakeProviderClient provider = new();
        StemCodeClient client = SdkTestHarness.CreateBuilder(provider)
            .UseModelMiddleware((context, _) => Task.FromResult(
                FakeProviderClient.CreatePayload(context.Request.ProviderProfile.ProviderKind, "from middleware")))
            .Build();
        await using (client)
        {
            await client.InitializeAsync();
            (await client.RunTurnAsync("x")).ResponseText.Should().Be("from middleware");
        }

        provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ToolMiddleware_Should_ObserveAndDenyToolCalls()
    {
        ProbeTool tool = new();
        FakeProviderClient provider = new(request => FakeProviderClient.HasToolResult(request)
            ? "done"
            : FakeProviderClient.ToolCallReply("sdk_probe"));
        List<string> observed = [];
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider)
            .UseProfile(ProbeTool.Profile)
            .AddTool(tool)
            .AutoApproveTools()
            .UseToolMiddleware((context, next) =>
            {
                observed.Add(context.ToolCall.Name);
                return Task.FromResult(context.Deny("blocked by policy"));
            })
            .BuildAgent();

        StemResponse response = await agent.RunAsync("use the tool");

        response.Text.Should().Be("done");
        observed.Should().Equal("sdk_probe");
        tool.Executions.Should().Be(0);
        provider.Requests[^1].Messages.Should().Contain(m => m.Role == "tool" && (m.Content ?? "").Contains("blocked by policy"));
    }

    [Fact]
    public async Task ToolMiddleware_Should_LetAllowedCallsRun()
    {
        ProbeTool tool = new();
        FakeProviderClient provider = new(request => FakeProviderClient.HasToolResult(request)
            ? "done"
            : FakeProviderClient.ToolCallReply("sdk_probe"));
        int calls = 0;
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider)
            .UseProfile(ProbeTool.Profile)
            .AddTool(tool)
            .AutoApproveTools()
            .UseToolMiddleware(async (context, next) =>
            {
                calls++;
                ToolInvocationResult result = await next(context);
                result.Result.IsSuccess.Should().BeTrue();
                return result;
            })
            .BuildAgent();

        await agent.RunAsync("use the tool");

        calls.Should().Be(1);
        tool.Executions.Should().Be(1);
    }

    [Fact]
    public async Task AsBuilder_Should_WrapAnyAgent_AndKeepSessionsCompatible()
    {
        StemAgentTests.UpperCaseAgent inner = new();
        IStemAgent wrapped = inner.AsBuilder()
            .UseResponseMiddleware((_, response) => ValueTask.FromResult(response with { Text = "[" + response.Text + "]" }))
            .Build();
        await using StemSession session = await wrapped.CreateSessionAsync();

        (await wrapped.RunAsync("a", session)).Text.Should().Be("[A]");
        (await inner.RunAsync("b", session)).Text.Should().Be("B");
        wrapped.Id.Should().Be(inner.Id);
    }
}
