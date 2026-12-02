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
    [InlineData("""{"action":"middle_click","window_id":"123:456","x":1,"y":2}""", "middle_click")]
    [InlineData("""{"action":"triple_click","window_id":"123:456","x":1,"y":2}""", "triple_click")]
    [InlineData("""{"action":"wait","window_id":"123:456","duration_ms":500}""", "wait")]
    [InlineData("""{"action":"drag","window_id":"123:456","start_x":10,"start_y":20,"x":30,"y":40}""", "drag")]
    [InlineData("""{"action":"element_click","window_id":"123:456","element_id":"ABCDEF0123456789ABCDEF01","element_name":"Save","element_role":"Button"}""", "element_click")]
    [InlineData("""{"action":"background_press","window_id":"123:456","element_id":"ABCDEF0123456789ABCDEF01","element_name":"Save","element_role":"Button"}""", "background_press")]
    [InlineData("""{"action":"clipboard_read"}""", "clipboard_read")]
    [InlineData("""{"action":"clipboard_write","text":"Sample text"}""", "clipboard_write")]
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
    [InlineData("""{"action":"wait","window_id":"123:456","duration_ms":5001}""")]
    [InlineData("""{"action":"wait","window_id":"123:456","duration_ms":0}""")]
    [InlineData("""{"action":"drag","window_id":"123:456","start_x":-1,"start_y":20,"x":30,"y":40}""")]
    [InlineData("""{"action":"drag","window_id":"123:456","x":30,"y":40}""")]
    [InlineData("""{"action":"clipboard_read","window_id":"123:456"}""")]
    [InlineData("""{"action":"clipboard_write","text":"bad\u0000text"}""")]
    [InlineData("""{"action":"clipboard_write","text":""}""")]
    [InlineData("""{"action":"background_press","window_id":"123:456","element_id":"ABCDEF0123456789ABCDEF01","element_name":"Save"}""")]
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

    [Theory]
    [InlineData("""{"action":"tree","window_id":"123:456"}""", "tree")]
    [InlineData("""{"action":"zoom","window_id":"123:456","x":10,"y":20,"width":50,"height":60,"max_edge":1920}""", "zoom")]
    [InlineData("""{"action":"screenshot","window_id":"123:456","max_edge":800}""", "screenshot")]
    public void ParsesAdvancedScreenActions(string json, string action)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        ComputerScreenTool.Parse(doc.RootElement).Action.Should().Be(action);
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
