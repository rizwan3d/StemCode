using System.Text.Json;
using FluentAssertions;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Application.Permissions;
using StemCode.Application.Tools;

namespace StemCode.Tests.Application.Tools;

public sealed class ComputerDesktopToolsTests
{
    [Theory]
    [InlineData("""{"action":"click","window_id":"123:456","x":0,"y":20}""", "click")]
    [InlineData("""{"action":"move","window_id":"123:456","x":10,"y":20}""", "move")]
    [InlineData("""{"action":"key","window_id":"123:456","key":"enter"}""", "key")]
    [InlineData("""{"action":"type","window_id":"123:456","text":"hello"}""", "type")]
    [InlineData("""{"action":"scroll","window_id":"123:456","x":10,"y":20,"direction":"down","amount":2}""", "scroll")]
    [InlineData("""{"action":"right_click","window_id":"123:456","x":10,"y":20}""", "right_click")]
    [InlineData("""{"action":"double_click","window_id":"123:456","x":10,"y":20}""", "double_click")]
    public void AcceptsSupportedInput(string json, string action)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        ComputerInputTool.Parse(doc.RootElement).Action.Should().Be(action);
    }

    [Theory]
    [InlineData("""{"action":"click","window_id":"123:456","x":-1,"y":20}""")]
    [InlineData("""{"action":"click","window_id":"123:456","x":1}""")]
    [InlineData("""{"action":"key","window_id":"123:456","key":"unknown"}""")]
    [InlineData("""{"action":"type","window_id":"123:456","text":"hello\nworld"}""")]
    [InlineData("""{"action":"move","window_id":"123:456","x":2,"y":3,"extra":true}""")]
    [InlineData("""{"action":"key","window_id":"bad","key":"enter"}""")]
    [InlineData("""{"action":"scroll","window_id":"123:456","x":10,"y":20,"direction":"down","amount":11}""")]
    public void RejectsInvalidInput(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        Action parse = () => ComputerInputTool.Parse(doc.RootElement);
        parse.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AcceptsPortalObservationWithoutWindowIdentity()
    {
        using JsonDocument doc = JsonDocument.Parse("""{"action":"observe"}""");
        ComputerScreenTool.Parse(doc.RootElement).Action.Should().Be("observe");
    }

    [Fact]
    public void ScreenshotRequiresWindowIdentity()
    {
        using JsonDocument doc = JsonDocument.Parse("""{"action":"screenshot"}""");
        Action parse = () => ComputerScreenTool.Parse(doc.RootElement);
        parse.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DesktopToolsRequireApprovalAndAreWriteLike()
    {
        IComputerDesktopService desktop = new NeverCalledDesktop();
        ITool[] tools = [new ComputerScreenTool(desktop), new ComputerInputTool(desktop)];
        foreach (ITool tool in tools)
        {
            ToolPermissionPolicy policy = new ToolPermissionParser().Parse(tool.Name, tool.PermissionRequirements);
            policy.ApprovalMode.Should().Be(ToolApprovalMode.RequireApproval);
            policy.ToolTags.Should().Contain("computer").And.Contain("edit");
            using JsonDocument schema = JsonDocument.Parse(tool.Schema);
            schema.RootElement.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        }
    }

    [Fact]
    public async Task PlanningDoesNotTouchDesktop()
    {
        ComputerScreenTool tool = new(new NeverCalledDesktop());
        using JsonDocument doc = JsonDocument.Parse("""{"action":"inspect"}""");
        ToolExecutionContext context = new("test", tool.Name, doc.RootElement, TestSessionFactory.Create(), ConversationExecutionPhase.Planning);
        ToolResult result = await tool.ExecuteAsync(context, CancellationToken.None);
        result.Status.Should().Be(ToolResultStatus.PermissionDenied);
    }

    private sealed class NeverCalledDesktop : IComputerDesktopService
    {
        public Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("The desktop must not be accessed by this test.");
    }
}
