using System.Text.Json;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Application.Tools.Serialization;

namespace StemCode.Application.Tools;

internal sealed class ComputerScreenTool(IComputerDesktopService desktop, IComputerAccessSettings? accessSettings = null) : ITool
{
    public string Name => AgentToolNames.ComputerScreen;
    public string Description => "Inspect a foreground window on Windows, Linux X11 or macOS and capture it by window_id, automatically resizing the result. Zoom crops the native window image before resizing. Tree reads bounded accessibility roles and labels without editable values. On Wayland, inspect reports capabilities and observe requests a user-selected screenshot through the desktop portal. Visual capture requires individual consent. Screenshots may be sent to the configured provider; never capture sensitive information.";
    public string PermissionRequirements => """
        {"approvalMode":"RequireApproval","toolTags":["computer","edit"]}
        """;
    public string Schema => """
        {"type":"object","properties":{"action":{"type":"string","enum":["inspect","screenshot","zoom","tree","observe"]},"window_id":{"type":"string","description":"Required for screenshot or zoom; copy the exact window_id from inspect."},"x":{"type":"integer","minimum":0,"maximum":8191},"y":{"type":"integer","minimum":0,"maximum":8191},"width":{"type":"integer","minimum":1,"maximum":8192},"height":{"type":"integer","minimum":1,"maximum":8192},"max_edge":{"type":"integer","minimum":256,"maximum":1920}},"required":["action"],"additionalProperties":false}
        """;

    public Task<ToolResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
        => ComputerDesktopToolSupport.ExecuteAsync(context, desktop, accessSettings, cancellationToken, Parse);

    internal static ComputerDesktopRequest Parse(JsonElement arguments)
    {
        string action = ComputerDesktopToolSupport.ReadString(arguments, "action");
        int count = arguments.EnumerateObject().Count();
        bool hasEdge = arguments.TryGetProperty("max_edge", out _);
        int edge = hasEdge ? ComputerInputTool.ReadInt(arguments, "max_edge", 256, 1920) : 0;
        return action switch
        {
            "inspect" when count == 1 => new ComputerDesktopRequest(action),
            "observe" when count == 1 + (hasEdge ? 1 : 0) => new ComputerDesktopRequest(action, MaxImageEdge: edge),
            "tree" when count == 2 && !hasEdge => new ComputerDesktopRequest(action, WindowId: ComputerDesktopToolSupport.ReadWindowId(arguments)),
            "screenshot" when count == 2 + (hasEdge ? 1 : 0) =>
                new ComputerDesktopRequest(action, WindowId: ComputerDesktopToolSupport.ReadWindowId(arguments), MaxImageEdge: edge),
            "zoom" when count == 6 + (hasEdge ? 1 : 0) =>
                new ComputerDesktopRequest(action, ComputerInputTool.ReadInt(arguments, "x", 0, 8191),
                    ComputerInputTool.ReadInt(arguments, "y", 0, 8191), WindowId: ComputerDesktopToolSupport.ReadWindowId(arguments),
                    RegionWidth: ComputerInputTool.ReadInt(arguments, "width", 1, 8192),
                    RegionHeight: ComputerInputTool.ReadInt(arguments, "height", 1, 8192), MaxImageEdge: edge),
            _ => throw new ArgumentException("Invalid screen action arguments.")
        };
    }
}

internal sealed class ComputerInputTool(IComputerDesktopService desktop, IComputerAccessSettings? accessSettings = null) : ITool
{
    public string Name => AgentToolNames.ComputerInput;
    public string Description => "Perform one approved action in the exact foreground window identified by computer_screen. Coordinates are relative to its upper-left corner in the reported window units (macOS points or desktop pixels). Supports explicit background button invocation for allowed apps, approved plain-text clipboard access, semantic element clicks, movement, left/right/middle/double/triple click, bounded waits, same-window dragging and scrolling, navigation keys and short plain text. Inspect again after changes. Never type credentials or operate unrelated or sensitive applications.";
    public string PermissionRequirements => """
        {"approvalMode":"RequireApproval","toolTags":["computer","edit"]}
        """;
    public string Schema => """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["move","click","right_click","middle_click","double_click","triple_click","drag","element_click","background_press","clipboard_read","clipboard_write","scroll","key","type","wait"]},
          "window_id":{"type":"string","description":"Exact window identifier from computer_screen inspect."},
          "x":{"type":"integer","minimum":0,"maximum":8191},
          "y":{"type":"integer","minimum":0,"maximum":8191},
          "start_x":{"type":"integer","minimum":0,"maximum":8191},
          "start_y":{"type":"integer","minimum":0,"maximum":8191},
          "element_id":{"type":"string","description":"Exact identifier from the latest accessibility tree."},
          "element_name":{"type":"string","maxLength":120},
          "element_role":{"type":"string","maxLength":120},
          "duration_ms":{"type":"integer","minimum":100,"maximum":5000},
          "direction":{"type":"string","enum":["up","down","left","right"]},
          "amount":{"type":"integer","minimum":1,"maximum":10},
          "key":{"type":"string","enum":["enter","escape","tab","backspace","delete","left","right","up","down","home","end","page_up","page_down","space"]},
          "text":{"type":"string","minLength":1,"maxLength":4096}
        },"required":["action"],"additionalProperties":false}
        """;

    public Task<ToolResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
        => ComputerDesktopToolSupport.ExecuteAsync(context, desktop, accessSettings, cancellationToken, Parse);

    internal static ComputerDesktopRequest Parse(JsonElement arguments)
    {
        string action = ComputerDesktopToolSupport.ReadString(arguments, "action");
        int count = arguments.EnumerateObject().Count();
        if (action == "clipboard_read" && count == 1)
            return new ComputerDesktopRequest(action);
        if (action == "clipboard_write" && count == 2)
        {
            string text = ComputerDesktopToolSupport.ReadString(arguments, "text");
            if (text.Length > 4096 || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                throw new ArgumentException("Clipboard accepts at most 4096 plain-text characters.");
            return new ComputerDesktopRequest(action, Text: text);
        }
        string windowId = ComputerDesktopToolSupport.ReadWindowId(arguments);
        switch (action)
        {
            case "move":
            case "click":
            case "right_click":
            case "middle_click":
            case "double_click":
            case "triple_click":
                if (count != 4)
                    throw new ArgumentException("Pointer actions require action, window_id, x and y.");
                return new ComputerDesktopRequest(action, ReadInt(arguments, "x", 0, 8191), ReadInt(arguments, "y", 0, 8191), WindowId: windowId);
            case "background_press":
            case "element_click":
                if (count != 5)
                    throw new ArgumentException("Element click requires action, window_id, element_id, element_name and element_role.");
                string id = ComputerDesktopToolSupport.ReadString(arguments, "element_id");
                string name = ComputerDesktopToolSupport.ReadString(arguments, "element_name");
                string role = ComputerDesktopToolSupport.ReadString(arguments, "element_role");
                if (id.Length != 24 || !id.All(char.IsAsciiHexDigitUpper) ||
                    name.Length > 120 || role.Length > 120 || name.Any(char.IsControl) || role.Any(char.IsControl))
                    throw new ArgumentException("Use exact element identity, name and role from the accessibility tree.");
                return new ComputerDesktopRequest(action, WindowId: windowId, ElementId: id, ElementName: name, ElementRole: role);
            case "drag":
                if (count != 6)
                    throw new ArgumentException("Drag requires action, window_id, start_x, start_y, x and y.");
                return new ComputerDesktopRequest(action, ReadInt(arguments, "x", 0, 8191),
                    ReadInt(arguments, "y", 0, 8191), WindowId: windowId,
                    StartX: ReadInt(arguments, "start_x", 0, 8191), StartY: ReadInt(arguments, "start_y", 0, 8191));
            case "wait":
                if (count != 3)
                    throw new ArgumentException("Wait requires action, window_id and duration_ms.");
                return new ComputerDesktopRequest(action, WindowId: windowId, DurationMs: ReadInt(arguments, "duration_ms", 100, 5000));
            case "scroll":
                string direction = ComputerDesktopToolSupport.ReadString(arguments, "direction");
                if (count != 6 || direction is not ("up" or "down" or "left" or "right"))
                    throw new ArgumentException("Scroll requires action, window_id, x, y, direction and amount.");
                return new ComputerDesktopRequest(action, ReadInt(arguments, "x", 0, 8191), ReadInt(arguments, "y", 0, 8191),
                    WindowId: windowId, Direction: direction, Amount: ReadInt(arguments, "amount", 1, 10));
            case "key":
                string key = ComputerDesktopToolSupport.ReadString(arguments, "key");
                if (count != 3 || key is not ("enter" or "escape" or "tab" or "backspace" or "delete" or "left" or "right" or "up" or "down" or "home" or "end" or "page_up" or "page_down" or "space"))
                    throw new ArgumentException("Expected one supported navigation key.");
                return new ComputerDesktopRequest(action, Key: key, WindowId: windowId);
            case "type":
                string value = ComputerDesktopToolSupport.ReadString(arguments, "text");
                if (count != 3 || value.Length > 256 || value.Any(char.IsControl))
                    throw new ArgumentException("Text must contain 1 to 256 characters without control characters.");
                return new ComputerDesktopRequest(action, Text: value, WindowId: windowId);
            default:
                throw new ArgumentException("Unknown computer input action.");
        }
    }

    internal static int ReadInt(JsonElement arguments, string name, int min, int max)
    {
        if (!arguments.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result) ||
            result < min || result > max)
            throw new ArgumentException($"'{name}' must be an integer between {min} and {max}.");
        return result;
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

    internal static string ReadWindowId(JsonElement arguments)
    {
        string value = ReadString(arguments, "window_id");
        string[] parts = value.Split(':');
        if (parts.Length != 2 || value.Length > 40 || !parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit)) ||
            !uint.TryParse(parts[0], out uint pid) || pid == 0 ||
            !ulong.TryParse(parts[1], out ulong handle) || handle == 0)
            throw new ArgumentException("Use the exact window_id returned by inspect.");
        return value;
    }

    internal static async Task<ToolResult> ExecuteAsync(
        ToolExecutionContext context, IComputerDesktopService desktop, IComputerAccessSettings? accessSettings, CancellationToken cancellationToken,
        Func<JsonElement, ComputerDesktopRequest> parse)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            // Reject duplicate names rather than letting the last value silently replace an approved argument.
            var names = context.Arguments.EnumerateObject().Select(property => property.Name).ToArray();
            if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw new ArgumentException("Duplicate argument names are not allowed.");
            ComputerDesktopRequest request = parse(context.Arguments);
            if (context.ExecutionPhase == ConversationExecutionPhase.Planning ||
                context.Session.AgentProfile.PermissionIntent.EditMode == AgentProfileEditMode.ReadOnly)
                return ToolResultFactory.PermissionDenied("computer_restricted", "Computer tools are not available in planning or read-only profiles.");

            if (!IsEnabled(accessSettings, context.Session.WorkspacePath))
                return ToolResultFactory.PermissionDenied("computer_disabled", "Desktop access is disabled. Use /computer enable project or /computer enable global.");

            ComputerDesktopResult result = await desktop.ExecuteAsync(request with { SessionId = context.Session.SessionId }, cancellationToken);

            using MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("action", result.Action);
                writer.WriteString("window_id", result.WindowId);
                writer.WriteString("backend", result.Backend ?? (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "x11"));
                writer.WriteBoolean("window_input_supported", result.WindowInputSupported);
                writer.WriteString("window_title", result.WindowTitle);
                writer.WriteString("application", result.Application);
                writer.WriteNumber("width", result.Width);
                writer.WriteNumber("height", result.Height);
                writer.WriteNumber("cursor_x", result.CursorX);
                writer.WriteNumber("cursor_y", result.CursorY);
                writer.WriteString("coordinate_unit", OperatingSystem.IsMacOS() ? "point" : "pixel");
                if (result.ScreenshotPng is { Length: >= 24 } png)
                {
                    writer.WriteNumber("image_origin_x", request.Action == "zoom" ? request.X : 0);
                    writer.WriteNumber("image_origin_y", request.Action == "zoom" ? request.Y : 0);
                    writer.WriteNumber("image_region_width", request.Action == "zoom" ? request.RegionWidth : result.Width);
                    writer.WriteNumber("image_region_height", request.Action == "zoom" ? request.RegionHeight : result.Height);
                    writer.WriteNumber("image_width", System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
                    writer.WriteNumber("image_height", System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
                }
                if (result.Elements is not null)
                {
                    writer.WriteStartArray("elements");
                    foreach (ComputerElement element in result.Elements)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("element_id", element.Id);
                        writer.WriteString("name", element.Name);
                        writer.WriteString("role", element.Role);
                        writer.WriteNumber("x", element.X);
                        writer.WriteNumber("y", element.Y);
                        writer.WriteNumber("width", element.Width);
                        writer.WriteNumber("height", element.Height);
                        writer.WriteNumber("depth", element.Depth);
                        writer.WriteBoolean("clickable", element.Clickable);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteBoolean("tree_bounded", true);
                }
                if (result.ClipboardText is not null)
                {
                    writer.WriteString("clipboard_text", result.ClipboardText);
                    writer.WriteBoolean("untrusted_clipboard_content", true);
                }
                writer.WriteBoolean("image_attached", result.ScreenshotPng is not null);
                writer.WriteEndObject();
            }
            ConversationAttachment? image = result.ScreenshotPng is null ? null :
                new ConversationAttachment("computer-window.png", "image/png", Convert.ToBase64String(result.ScreenshotPng));
            return new ToolResult(ToolResultStatus.Success, $"Computer action '{result.Action}' completed.",
                System.Text.Encoding.UTF8.GetString(stream.ToArray()))
            {
                EphemeralImage = image
            };
        }
        catch (ArgumentException ex)
        {
            return ToolResultFactory.InvalidArguments("invalid_computer_arguments", ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or PlatformNotSupportedException or JsonException)
        {
            return ToolResultFactory.ExecutionError("computer_failed", ex.Message);
        }
    }
}
