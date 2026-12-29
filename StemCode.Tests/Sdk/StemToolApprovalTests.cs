using FluentAssertions;
using StemCode.Application.Models;
using StemCode.Sdk;

namespace StemCode.Tests.Sdk;

public sealed class StemToolApprovalTests
{
    [Theory]
    [InlineData(PermissionApprovalChoice.AllowOnce, 1)]
    [InlineData(PermissionApprovalChoice.DenyOnce, 0)]
    public async Task UseToolApproval_Should_DecideCallsThatRequireApproval(PermissionApprovalChoice choice, int expectedExecutions)
    {
        ProbeTool tool = new(requireApproval: true);
        FakeProviderClient provider = new(request => FakeProviderClient.HasToolResult(request)
            ? "done"
            : FakeProviderClient.ToolCallReply("sdk_probe"));
        List<StemToolApprovalRequest> requests = [];
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider)
            .UseProfile(ProbeTool.Profile)
            .AddTool(tool)
            .UseToolApproval((request, _) =>
            {
                requests.Add(request);
                return ValueTask.FromResult(choice);
            })
            .BuildAgent();

        StemResponse response = await agent.RunAsync("use the tool");

        response.Text.Should().Be("done");
        requests.Should().ContainSingle().Which.ToolName.Should().Be("sdk_probe");
        tool.Executions.Should().Be(expectedExecutions);
    }

    [Fact]
    public async Task UseToolApproval_Should_NotBeAsked_ForAutomaticTools()
    {
        ProbeTool tool = new();
        FakeProviderClient provider = new(request => FakeProviderClient.HasToolResult(request)
            ? "done"
            : FakeProviderClient.ToolCallReply("sdk_probe"));
        int asked = 0;
        IStemAgent agent = SdkTestHarness.CreateBuilder(provider)
            .UseProfile(ProbeTool.Profile)
            .AddTool(tool)
            .UseToolApproval((_, _) =>
            {
                asked++;
                return ValueTask.FromResult(PermissionApprovalChoice.DenyOnce);
            })
            .BuildAgent();

        await agent.RunAsync("use the tool");

        asked.Should().Be(0);
        tool.Executions.Should().Be(1);
    }
}
