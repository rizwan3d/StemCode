using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

internal sealed class LinuxComputerDesktopService : IComputerDesktopService
{
    private static string Xdotool => ComputerProcess.FindSystemExecutable("xdotool");

    internal static bool IsLocalX11(string? display, string? session, string? wayland)
        => string.IsNullOrEmpty(wayland) &&
            (string.IsNullOrEmpty(session) || session.Equals("x11", StringComparison.OrdinalIgnoreCase)) &&
            display is not null && Regex.IsMatch(display, @"^:[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant);

    public async Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux() || !IsLocalX11(Environment.GetEnvironmentVariable("DISPLAY"),
            Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            throw new PlatformNotSupportedException("Linux computer tools currently require a local X11 session. Wayland and remote displays are not supported.");

        await Task.Delay(TimeSpan.FromSeconds(3), token);
        Window window = await InspectAsync(token);
        request.AuthorizeApplication?.Invoke(window.Application);
        if (request.Action != "inspect" && window.Id != request.WindowId)
            throw new InvalidOperationException("Foreground window changed. Inspect again before performing an action.");

        byte[]? image = null;
        string originalAction = request.Action;
        IReadOnlyList<ComputerElement>? elements = null;
        if (request.Action is "tree" or "element_click")
        {
            (int ox, int oy) = Origin(window);
            elements = await ComputerAccessibility.LinuxAsync(window.Pid, window.Title, ox, oy, window.Width, window.Height, token);
            await VerifyAsync(window, token);
            if (Origin(window) != (ox, oy))
                throw new InvalidOperationException("Window moved during accessibility inspection.");
            if (request.Action == "element_click")
            {
                (int ex, int ey) = ComputerAccessibility.Resolve(elements, request);
                request = request with { Action = "click", X = ex, Y = ey };
                elements = null;
            }
        }
        switch (request.Action)
        {
            case "inspect":
            case "tree":
                break;
            case "screenshot":
            case "zoom":
                if ((long)window.Width * window.Height > ComputerImageTransform.MaxSourcePixels)
                    throw new InvalidOperationException("Resize the window before capturing it.");
                await VerifyAsync(window, token);
                image = await CaptureAsync(window.Handle, token);
                if (image.Length < 24 || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(image.AsSpan(16)) != window.Width ||
                    System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(image.AsSpan(20)) != window.Height)
                    throw new InvalidOperationException("The screenshot geometry does not match the approved window.");
                image = ComputerImageTransform.FromPng(image, request, window.Width, window.Height);
                await VerifyAsync(window, token);
                break;
            case "drag":
                ComputerDrag.Validate(request, window.Width, window.Height);
                await VerifyAsync(window, token);
                WithPointer(window, request.X, request.Y, move: false, checkLocation: false);
                WithPointer(window, request.StartX, request.StartY, move: true);
                await VerifyAsync(window, token);
                WithPointer(window, request.StartX, request.StartY, move: false);
                nint display = Open();
                try
                {
                    // Use the XTest extension for a paired press and release on the same connection.
                    if (XTestFakeButtonEvent(display, 1, 1, 0) == 0)
                        throw new InvalidOperationException("X11 did not accept the drag start.");
                    XSync(display, 0);
                    foreach ((int stepX, int stepY) in ComputerDrag.Steps(request))
                    {
                        token.ThrowIfCancellationRequested();
                        await VerifyAsync(window, token);
                        WithPointer(window, stepX, stepY, move: true, dragging: true);
                        await Task.Delay(25, token);
                    }
                    await VerifyAsync(window, token);
                    WithPointer(window, request.X, request.Y, move: false, dragging: true);
                }
                finally
                {
                    try { XTestFakeButtonEvent(display, 1, 0, 0); XSync(display, 0); }
                    finally { XCloseDisplay(display); }
                }
                break;
            case "move":
            case "click":
            case "right_click":
            case "middle_click":
            case "double_click":
            case "triple_click":
            case "scroll":
                if (request.X < 0 || request.Y < 0 || request.X >= window.Width || request.Y >= window.Height)
                    throw new ArgumentException("Pointer coordinates must lie inside the approved window.");
                await VerifyAsync(window, token);
                // X11 hit testing uses the actual hierarchy under the destination, including WM decorations.
                WithPointer(window, request.X, request.Y, move: true);
                await VerifyAsync(window, token);
                WithPointer(window, request.X, request.Y, move: false);
                token.ThrowIfCancellationRequested();
                if (request.Action is "click" or "right_click" or "middle_click" or "double_click" or "triple_click" or "scroll")
                {
                    string button = request.Action switch
                    {
                        "right_click" => "3",
                        "middle_click" => "2",
                        "scroll" => request.Direction switch { "up" => "4", "down" => "5", "left" => "6", "right" => "7", _ => throw new ArgumentException("Invalid scroll direction.") },
                        _ => "1"
                    };
                    int repeat = request.Action switch { "double_click" => 2, "triple_click" => 3, "scroll" => request.Amount, _ => 1 };
                    if (repeat is < 1 or > 10) throw new ArgumentException("Invalid repeat count.");
                    for (int i = 0; i < repeat; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        await VerifyAsync(window, token);
                        WithPointer(window, request.X, request.Y, move: false);
                        await ComputerProcess.TextAsync(Xdotool, ["click", button], token);
                    }
                }
                break;
            case "key":
                await VerifyAsync(window, token);
                WithPointer(window, null, null, move: false);
                string key = request.Key switch
                {
                    "enter" => "Return", "escape" => "Escape", "tab" => "Tab", "backspace" => "BackSpace",
                    "delete" => "Delete", "left" => "Left", "right" => "Right", "up" => "Up", "down" => "Down",
                    "home" => "Home", "end" => "End", "page_up" => "Page_Up", "page_down" => "Page_Down",
                    "space" => "space", _ => throw new ArgumentException("Unsupported navigation key.")
                };
                await ComputerProcess.TextAsync(Xdotool, ["key", key], token);
                break;
            case "type":
                if (string.IsNullOrEmpty(request.Text) || request.Text.Length > 256 || request.Text.Any(char.IsControl))
                    throw new ArgumentException("Invalid plain text.");
                await VerifyAsync(window, token);
                WithPointer(window, null, null, move: false);
                await ComputerProcess.TextAsync(Xdotool, ["type", "--delay", "0", "--file", "-"], token, request.Text);
                break;
            default:
                throw new ArgumentException("Unsupported computer action.");
        }
        (int x, int y) = Cursor(window);
        return new ComputerDesktopResult(originalAction, window.Width, window.Height, x, y, window.Id, window.Title, window.Application, image, Elements: elements);
    }

    private static async Task<byte[]> CaptureAsync(string handle, CancellationToken token)
    {
        string executable;
        List<string> args = [];
        try { executable = ComputerProcess.FindSystemExecutable("import"); }
        catch (InvalidOperationException)
        {
            executable = ComputerProcess.FindSystemExecutable("magick");
            args.Add("import");
        }
        args.AddRange(["-limit", "memory", "64MiB", "-limit", "map", "64MiB", "-limit", "disk", "0",
            "-silent", "-window", handle, "png24:-"]);
        return await ComputerProcess.RunAsync(executable, args, ComputerImageTransform.MaxSourceBytes, token);
    }

    private sealed record Window(string Handle, uint Pid, int Width, int Height, string Title, string Application)
    {
        internal string Id => FormattableString.Invariant($"{Pid}:{Handle}");
    }

    internal async Task<ComputerDesktopResult> PressBackgroundAsync(ComputerBackgroundTarget target, ComputerElement element,
        Action<string> authorize, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux() || !IsLocalX11(Environment.GetEnvironmentVariable("DISPLAY"),
            Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            throw new PlatformNotSupportedException("Verified background actions require a local X11 session.");
        string handle = target.WindowId.Split(':')[1];
        string pidText = await ComputerProcess.TextAsync(Xdotool, ["getwindowpid", handle], token);
        if (!uint.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out uint pid) || pid == 0)
            throw new InvalidOperationException("Window owner changed.");
        string title = await ComputerProcess.TextAsync(Xdotool, ["getwindowname", handle], token);
        using Process process = Process.GetProcessById(checked((int)pid));
        (int width, int height) = Geometry(uint.Parse(handle, CultureInfo.InvariantCulture));
        Window window = new(handle, pid, width, height, title, process.ProcessName);
        ComputerDesktopResult result = new("background_press", width, height, -1, -1, window.Id, title, window.Application);
        target.Verify(result);
        authorize(window.Application);
        (int ox, int oy) = Origin(window);
        token.ThrowIfCancellationRequested();
        await ComputerAccessibility.InvokeLinuxButtonAsync(target, element, ox, oy, token);
        return result;
    }

    private static async Task<Window> InspectAsync(CancellationToken token)
    {
        string handle = await ComputerProcess.TextAsync(Xdotool, ["getactivewindow"], token);
        if (!uint.TryParse(handle, NumberStyles.None, CultureInfo.InvariantCulture, out uint id) || id == 0)
            throw new InvalidOperationException("No active X11 window.");
        handle = id.ToString(CultureInfo.InvariantCulture);
        string pidText = await ComputerProcess.TextAsync(Xdotool, ["getwindowpid", handle], token);
        if (!uint.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out uint pid) || pid == 0 || pid == Environment.ProcessId)
            throw new InvalidOperationException("The active window has no usable application identity.");
        string title = await ComputerProcess.TextAsync(Xdotool, ["getwindowname", handle], token);
        string app;
        using (Process process = Process.GetProcessById(checked((int)pid))) app = process.ProcessName;
        (int width, int height) = Geometry(id);
        if (width is < 1 or > 8192 || height is < 1 or > 8192)
            throw new InvalidOperationException("Window dimensions exceed the supported limit.");
        if (await ComputerProcess.TextAsync(Xdotool, ["getactivewindow"], token) != handle)
            throw new InvalidOperationException("Foreground window changed during inspection.");
        return new Window(handle, pid, width, height, title, app);
    }

    private static async Task VerifyAsync(Window expected, CancellationToken token)
    {
        Window actual = await InspectAsync(token);
        if (actual.Id != expected.Id || actual.Width != expected.Width || actual.Height != expected.Height)
            throw new InvalidOperationException("Window identity or geometry changed. Inspect again.");
    }

    private static (int Width, int Height) Geometry(uint window)
    {
        nint display = Open();
        try
        {
            if (XGetGeometry(display, window, out _, out _, out _, out uint width, out uint height, out _, out _) == 0)
                throw new InvalidOperationException("Unable to read X11 window geometry.");
            return (checked((int)width), checked((int)height));
        }
        finally { XCloseDisplay(display); }
    }

    private static (int X, int Y) Origin(Window window)
    {
        nint display = Open();
        try
        {
            nuint target = uint.Parse(window.Handle, CultureInfo.InvariantCulture);
            if (XGetGeometry(display, target, out nuint root, out _, out _, out _, out _, out _, out _) == 0 ||
                XTranslateCoordinates(display, target, root, 0, 0, out int x, out int y, out _) == 0)
                throw new InvalidOperationException("Cannot verify X11 window origin.");
            return (x, y);
        }
        finally { XCloseDisplay(display); }
    }

    private static (int X, int Y) Cursor(Window window)
    {
        nint display = Open();
        try
        {
            if (XQueryPointer(display, uint.Parse(window.Handle, CultureInfo.InvariantCulture), out _, out _, out _, out _, out int x, out int y, out _) == 0)
                return (-1, -1);
            return (x, y);
        }
        finally { XCloseDisplay(display); }
    }

    private static void WithPointer(Window window, int? x, int? y, bool move, bool dragging = false, bool checkLocation = true)
    {
        nint display = Open();
        try
        {
            nuint target = uint.Parse(window.Handle, CultureInfo.InvariantCulture);
            if (XQueryPointer(display, target, out nuint root, out _, out _, out _, out _, out _, out uint mask) == 0 ||
                (mask & (1u | 4u | 8u | 32u | 64u | 128u | 0x1f00u)) != (dragging ? 0x100u : 0u))
                throw new InvalidOperationException("Release held mouse buttons and keyboard modifiers before input.");
            if (x is null || y is null) return;
            if (XTranslateCoordinates(display, target, root, x.Value, y.Value, out int rx, out int ry, out nuint child) == 0)
                throw new InvalidOperationException("Unable to translate window coordinates.");
            // Walk the mapped child hierarchy at the intended root point, not merely its rectangle.
            bool found = false;
            nuint current = root;
            for (int depth = 0; depth < 64; depth++)
            {
                if (current == target) { found = true; break; }
                if (XTranslateCoordinates(display, root, current, rx, ry, out _, out _, out child) == 0 || child == 0 || child == current)
                    break;
                current = child;
            }
            if (!found) throw new InvalidOperationException("The requested point is covered by a different window.");
            if (move)
            {
                XWarpPointer(display, 0, root, 0, 0, 0, 0, rx, ry);
                XSync(display, 0);
            }
            else if (checkLocation && (XQueryPointer(display, target, out _, out _, out _, out _, out int actualX, out int actualY, out _) == 0 ||
                     actualX != x || actualY != y))
                throw new InvalidOperationException("Pointer moved away from the approved target.");
        }
        finally { XCloseDisplay(display); }
    }

    private static nint Open()
    {
        nint display = XOpenDisplay(0);
        return display != 0 ? display : throw new InvalidOperationException("Unable to connect to the local X11 display.");
    }

    [DllImport("libXtst.so.6")] private static extern int XTestFakeButtonEvent(nint display, uint button, int press, nuint delay);
    private const string X11 = "libX11.so.6";
    [DllImport(X11)] private static extern nint XOpenDisplay(nint name);
    [DllImport(X11)] private static extern int XCloseDisplay(nint display);
    [DllImport(X11)] private static extern int XGetGeometry(nint display, nuint drawable, out nuint root, out int x, out int y, out uint width, out uint height, out uint border, out uint depth);
    [DllImport(X11)] private static extern int XQueryPointer(nint display, nuint window, out nuint root, out nuint child, out int rootX, out int rootY, out int x, out int y, out uint mask);
    [DllImport(X11)] private static extern int XTranslateCoordinates(nint display, nuint source, nuint dest, int x, int y, out int destX, out int destY, out nuint child);
    [DllImport(X11)] private static extern int XWarpPointer(nint display, nuint source, nuint dest, int sourceX, int sourceY, uint sourceWidth, uint sourceHeight, int destX, int destY);
    [DllImport(X11)] private static extern int XSync(nint display, int discard);
}
