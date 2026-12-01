using System.Text.Json;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Application.Tools.Serialization;

namespace StemCode.Application.Tools;

internal sealed class ComputerScreenTool(IComputerDesktopService desktop, IComputerAccessSettings? accessSettings = null) : ITool
{
    public string Name => AgentToolNames.ComputerScreen;
    public string Description => "Inspect the primary Windows desktop or capture a temporary local screenshot. Requires explicit desktop access and approval. The result contains metadata, not image pixels.";
    public string PermissionRequirements => """
        {"approvalMode":"RequireApproval","toolTags":["computer","edit"]}
        """;
    public string Schema => """
        {"type":"object","properties":{"action":{"type":"string","enum":["inspect","screenshot"]}},"required":["action"],"additionalProperties":false}
        """;

    public Task<ToolResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
        => ComputerDesktopToolSupport.ExecuteAsync(context, desktop, accessSettings, cancellationToken, arguments =>
        {
            string action = ComputerDesktopToolSupport.ReadString(arguments, "action");
            if (arguments.EnumerateObject().Count() != 1 || action is not ("inspect" or "screenshot"))
                throw new ArgumentException("Expected only action: inspect or screenshot.");
            return new ComputerDesktopRequest(action);
        });
}

internal sealed class ComputerInputTool(IComputerDesktopService desktop, IComputerAccessSettings? accessSettings = null) : ITool
{
    public string Name => AgentToolNames.ComputerInput;
    public string Description => "Move or click the pointer, press a navigation key, or type short plain text on the primary Windows desktop. Requires explicit desktop access and approval. Never type credentials or interact with unrelated applications.";
    public string PermissionRequirements => """
        {"approvalMode":"RequireApproval","toolTags":["computer","edit"]}
        """;
    public string Schema => """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["move","click","key","type"]},
          "x":{"type":"integer","minimum":0,"maximum":8191},
          "y":{"type":"integer","minimum":0,"maximum":8191},
          "key":{"type":"string","enum":["enter","escape","tab","backspace","delete","left","right","up","down","home","end","page_up","page_down","space"]},
          "text":{"type":"string","minLength":1,"maxLength":256}
        },"required":["action"],"additionalProperties":false}
        """;

    public Task<ToolResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
        => ComputerDesktopToolSupport.ExecuteAsync(context, desktop, accessSettings, cancellationToken, Parse);

    internal static ComputerDesktopRequest Parse(JsonElement arguments)
    {
        string action = ComputerDesktopToolSupport.ReadString(arguments, "action");
        int count = arguments.EnumerateObject().Count();
        switch (action)
        {
            case "move":
            case "click":
                if (count != 3)
                    throw new ArgumentException("Pointer actions require exactly action, x and y.");
                return new ComputerDesktopRequest(action, ReadCoordinate(arguments, "x"), ReadCoordinate(arguments, "y"));
            case "key":
                string key = ComputerDesktopToolSupport.ReadString(arguments, "key");
                if (count != 2 || key is not ("enter" or "escape" or "tab" or "backspace" or "delete" or "left" or "right" or "up" or "down" or "home" or "end" or "page_up" or "page_down" or "space"))
                    throw new ArgumentException("Expected one supported navigation key.");
                return new ComputerDesktopRequest(action, Key: key);
            case "type":
                string value = ComputerDesktopToolSupport.ReadString(arguments, "text");
                if (count != 2 || value.Length > 256 || value.Any(char.IsControl))
                    throw new ArgumentException("Text must contain 1 to 256 characters without control characters.");
                return new ComputerDesktopRequest(action, Text: value);
            default:
                throw new ArgumentException("Unknown computer input action.");
        }
    }

    private static int ReadCoordinate(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int coordinate) ||
            coordinate is < 0 or > 8191)
            throw new ArgumentException($"'{name}' must be an integer between 0 and 8191.");
        return coordinate;
    }
}

internal static class ComputerDesktopToolSupport
{
    internal const string EnableVariable = "STEMCODE_ENABLE_COMPUTER";

    internal static bool IsEnabled(IComputerAccessSettings? settings, string workspacePath)
        => settings?.GetStatus(workspacePath).Enabled ??
            string.Equals(Environment.GetEnvironmentVariable(EnableVariable), "1", StringComparison.Ordinal);

    internal static string ReadString(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
            throw new ArgumentException($"'{name}' must be a non-empty string.");
        return text;
    }

    internal static async Task<ToolResult> ExecuteAsync(
        ToolExecutionContext context, IComputerDesktopService desktop, IComputerAccessSettings? accessSettings, CancellationToken cancellationToken,
        Func<JsonElement, ComputerDesktopRequest> parse)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ComputerDesktopRequest request = parse(context.Arguments);
            if (context.ExecutionPhase == ConversationExecutionPhase.Planning ||
                context.Session.AgentProfile.PermissionIntent.EditMode == AgentProfileEditMode.ReadOnly)
                return ToolResultFactory.PermissionDenied("computer_restricted", "Computer tools are not available in planning or read-only profiles.");

            if (!IsEnabled(accessSettings, context.Session.WorkspacePath))
                return ToolResultFactory.PermissionDenied("computer_disabled", "Desktop access is disabled. Use /computer enable project or /computer enable global.");

            ComputerDesktopResult result = await desktop.ExecuteAsync(request, cancellationToken);
            if (result.ScreenshotPath is not null)
                context.Session.RegisterTemporaryArtifact(result.ScreenshotPath, TemporaryArtifactRetention.Turn);

            // Explicit JSON writing keeps the tool compatible with native compilation.
            using MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("action", result.Action);
                writer.WriteNumber("width", result.Width);
                writer.WriteNumber("height", result.Height);
                writer.WriteNumber("cursor_x", result.CursorX);
                writer.WriteNumber("cursor_y", result.CursorY);
                if (result.ScreenshotPath is not null)
                    writer.WriteString("screenshot_path", result.ScreenshotPath);
                writer.WriteEndObject();
            }
            string message = result.ScreenshotPath is null
                ? $"Computer action '{result.Action}' completed."
                : $"Temporary desktop screenshot: {result.ScreenshotPath}";
            return ToolResult.Success(message, System.Text.Encoding.UTF8.GetString(stream.ToArray()));
        }
        catch (ArgumentException ex)
        {
            return ToolResultFactory.InvalidArguments("invalid_computer_arguments", ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            return ToolResultFactory.ExecutionError("computer_failed", ex.Message);
        }
    }
}
