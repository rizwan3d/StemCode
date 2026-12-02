using System.Runtime.InteropServices;
using System.Text;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

internal sealed class MacComputerDesktopService : IComputerDesktopService
{
    private const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string AX = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(double X, double Y);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(double X, double Y, double Width, double Height)
    {
        internal bool Contains(Point p) => p.X >= X && p.Y >= Y && p.X < X + Width && p.Y < Y + Height;
    }

    private sealed record Window(uint Id, int Pid, string Application, string Title, Rect Bounds)
    {
        internal string Identity => FormattableString.Invariant($"{Pid}:{Id}");
    }

    public async Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("This backend requires macOS.");
        if (AXIsProcessTrusted() == 0)
            throw new InvalidOperationException("Grant StemCode or its hosting application Accessibility permission in macOS System Settings.");

        await Task.Delay(TimeSpan.FromSeconds(3), token);
        Window window = FocusedWindow();
        request.AuthorizeApplication?.Invoke(window.Application);
        if (request.Action != "inspect" && request.WindowId != window.Identity)
            throw new InvalidOperationException("Foreground window changed. Inspect again.");
        byte[]? image = null;
        string originalAction = request.Action;
        IReadOnlyList<ComputerElement>? elements = null;
        if (request.Action is "tree" or "element_click")
        {
            elements = ReadAccessibility(window, token);
            Verify(window);
            if (request.Action == "element_click")
            {
                (int x, int y) = ComputerAccessibility.Resolve(elements, request);
                request = request with { Action = "click", X = x, Y = y };
                elements = null;
            }
        }
        if (request.Action is "screenshot" or "zoom")
        {
            if (CGPreflightScreenCaptureAccess() == 0)
                throw new InvalidOperationException("Grant Screen Recording permission in macOS System Settings before capturing a window.");
            if (window.Bounds.Width * window.Bounds.Height > ComputerImageTransform.MaxSourcePixels)
                throw new InvalidOperationException("Resize the window before capturing it.");
            image = await CaptureAsync(window, token);
            image = ComputerImageTransform.FromPng(image, request, (int)window.Bounds.Width, (int)window.Bounds.Height);
            Verify(window);
        }
        else if (request.Action is not ("inspect" or "tree"))
        {
            if ((CGEventSourceFlagsState(0) & 0x001e0000ul) != 0 ||
                CGEventSourceButtonState(0, 0) != 0 || CGEventSourceButtonState(0, 1) != 0 ||
                CGEventSourceButtonState(0, 2) != 0)
                throw new InvalidOperationException("Release mouse buttons and keyboard modifiers before input.");
            if (CGPreflightPostEventAccess() == 0)
                throw new InvalidOperationException("macOS has not granted permission to post input events.");
            Verify(window);
            token.ThrowIfCancellationRequested();
            switch (request.Action)
            {
                case "drag":
                    ComputerDrag.Validate(request, (int)window.Bounds.Width, (int)window.Bounds.Height);
                    Point start = new(window.Bounds.X + request.StartX, window.Bounds.Y + request.StartY);
                    Point finish = new(window.Bounds.X + request.X, window.Bounds.Y + request.Y);
                    VerifyPoint(window, start);
                    VerifyPoint(window, finish);
                    token.ThrowIfCancellationRequested();
                    PostMouse(5, start, 0, 0);
                    VerifyPoint(window, start);
                    Point last = start;
                    try
                    {
                        PostMouse(1, start, 0, 1);
                        foreach ((int x, int y) in ComputerDrag.Steps(request))
                        {
                            token.ThrowIfCancellationRequested();
                            Point next = new(window.Bounds.X + x, window.Bounds.Y + y);
                            VerifyPoint(window, next);
                            PostMouse(6, next, 0, 1);
                            last = next;
                            await Task.Delay(25, token);
                        }
                        VerifyPoint(window, finish);
                    }
                    finally { PostMouse(2, last, 0, 1); }
                    break;
                case "move":
                case "click":
                case "right_click":
                case "middle_click":
                case "double_click":
                case "triple_click":
                case "scroll":
                    if (request.X < 0 || request.Y < 0 || request.X >= window.Bounds.Width || request.Y >= window.Bounds.Height)
                        throw new ArgumentException("Pointer coordinates must be inside the approved window.");
                    Point point = new(window.Bounds.X + request.X, window.Bounds.Y + request.Y);
                    VerifyPoint(window, point);
                    PostMouse(5, point, 0, 0);
                    if (request.Action != "move")
                    {
                        VerifyPoint(window, point);
                        token.ThrowIfCancellationRequested();
                        if (request.Action == "scroll")
                        {
                            if (request.Amount is < 1 or > 10 || request.Direction is not ("up" or "down" or "left" or "right"))
                                throw new ArgumentException("Invalid scroll direction or amount.");
                            int vertical = request.Direction == "up" ? request.Amount : request.Direction == "down" ? -request.Amount : 0;
                            int horizontal = request.Direction == "left" ? request.Amount : request.Direction == "right" ? -request.Amount : 0;
                            Post(CGEventCreateScrollWheelEvent2(0, 1, 2, vertical, horizontal, 0));
                        }
                        else
                        {
                            bool right = request.Action == "right_click";
                            bool middle = request.Action == "middle_click";
                            uint button = right ? 1u : middle ? 2u : 0u;
                            uint down = right ? 3u : middle ? 25u : 1u;
                            uint up = right ? 4u : middle ? 26u : 2u;
                            int count = request.Action switch { "double_click" => 2, "triple_click" => 3, _ => 1 };
                            for (int i = 1; i <= count; i++)
                            {
                                token.ThrowIfCancellationRequested();
                                VerifyPoint(window, point);
                                PostMouse(down, point, button, i);
                                PostMouse(up, point, button, i);
                            }
                        }
                    }
                    break;
                case "key":
                    ushort key = request.Key switch
                    {
                        "enter" => 36, "escape" => 53, "tab" => 48, "backspace" => 51, "delete" => 117,
                        "left" => 123, "right" => 124, "up" => 126, "down" => 125, "home" => 115,
                        "end" => 119, "page_up" => 116, "page_down" => 121, "space" => 49,
                        _ => throw new ArgumentException("Unsupported navigation key.")
                    };
                    Post(CGEventCreateKeyboardEvent(0, key, 1));
                    Post(CGEventCreateKeyboardEvent(0, key, 0));
                    break;
                case "type":
                    if (string.IsNullOrEmpty(request.Text) || request.Text.Length > 256 || request.Text.Any(char.IsControl))
                        throw new ArgumentException("Invalid plain text.");
                    // Chunk at Unicode scalar boundaries and revalidate the focused window before each chunk.
                    foreach (Rune rune in request.Text.EnumerateRunes())
                    {
                        token.ThrowIfCancellationRequested();
                        Verify(window);
                        string value = rune.ToString();
                        nint text = Marshal.StringToHGlobalUni(value);
                        try
                        {
                            nint ev = CGEventCreateKeyboardEvent(0, 0, 1);
                            if (ev == 0) throw new InvalidOperationException("Unable to allocate a keyboard event.");
                            CGEventKeyboardSetUnicodeString(ev, (nuint)value.Length, text);
                            Post(ev);
                            Post(CGEventCreateKeyboardEvent(0, 0, 0));
                        }
                        finally { Marshal.FreeHGlobal(text); }
                    }
                    break;
                default:
                    throw new ArgumentException("Unsupported computer action.");
            }
        }
        Point cursor = Cursor();
        return new ComputerDesktopResult(originalAction, (int)window.Bounds.Width, (int)window.Bounds.Height,
            (int)(cursor.X - window.Bounds.X), (int)(cursor.Y - window.Bounds.Y),
            window.Identity, window.Title, window.Application, image, Elements: elements);
    }

    private static async Task<byte[]> CaptureAsync(Window window, CancellationToken token)
    {
        Verify(window);
        DirectoryInfo directory = Directory.CreateTempSubdirectory("stemcode-window-");
        string path = Path.Combine(directory.FullName, "window.png");
        try
        {
            await ComputerProcess.RunAsync("/usr/sbin/screencapture",
                ["-x", "-o", "-l", window.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), "-t", "png", path], 16_384, token);
            Verify(window);
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < 1 || stream.Length > ComputerImageTransform.MaxSourceBytes)
                throw new InvalidOperationException("Window screenshot exceeds the supported size. Resize the window.");
            byte[] png = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(png, token);
            return png;
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void Verify(Window expected)
    {
        Window current = FocusedWindow();
        if (current.Identity != expected.Identity || current.Bounds != expected.Bounds)
            throw new InvalidOperationException("Window identity, focus or geometry changed. Inspect again.");
    }

    private static void VerifyPoint(Window expected, Point point)
    {
        Verify(expected);
        Window? hit = ListWindows().FirstOrDefault(window => window.Bounds.Contains(point));
        if (hit?.Identity != expected.Identity)
            throw new InvalidOperationException("The requested point is obscured by another window.");
    }

    internal Task<ComputerDesktopResult> PressBackgroundAsync(ComputerBackgroundTarget target, ComputerElement element,
        Action<string> authorize, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS() || AXIsProcessTrusted() == 0)
            throw new PlatformNotSupportedException("macOS accessibility permission is required.");
        token.ThrowIfCancellationRequested();
        Window[] matches = ListWindows().Where(w => w.Identity == target.WindowId).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("Approved window is no longer visible.");
        Window window = matches[0];
        ComputerDesktopResult result = new("background_press", (int)window.Bounds.Width, (int)window.Bounds.Height,
            -1, -1, window.Identity, window.Title, window.Application);
        target.Verify(result);
        authorize(window.Application);

        nint app = AXUIElementCreateApplication(window.Pid);
        nint windows = 0, node = 0;
        try
        {
            if (app == 0) throw new InvalidOperationException("Unable to access the approved application.");
            AXUIElementSetMessagingTimeout(app, 0.5f);
            windows = OptionalAttribute(app, "AXWindows");
            if (windows == 0 || CFGetTypeID(windows) != CFArrayGetTypeID())
                throw new InvalidOperationException("No accessible application windows.");
            nint count = CFArrayGetCount(windows);
            if (count > 128) throw new InvalidOperationException("Too many accessible windows to verify.");
            for (nint i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                nint candidate = CFArrayGetValueAtIndex(windows, i);
                AXUIElementSetMessagingTimeout(candidate, 0.25f);
                if (ReadStringAttribute(candidate, "AXTitle") != window.Title ||
                    !MatchesBounds(candidate, window.Bounds.X, window.Bounds.Y, window.Bounds.Width, window.Bounds.Height, 2))
                    continue;
                if (node != 0) throw new InvalidOperationException("Ambiguous accessibility window identity.");
                node = CFRetain(candidate);
            }
            if (node == 0) throw new InvalidOperationException("Cannot match the approved window's accessibility root.");
            string[] parts = element.NativePath!.Split('.');
            if (parts.Length > 7 || parts[0] != "0") throw new InvalidOperationException("Invalid accessibility path.");
            foreach (string part in parts.Skip(1))
            {
                token.ThrowIfCancellationRequested();
                VerifyOwner(node, window.Pid);
                if (!int.TryParse(part, out int index) || index < 0 || index >= 60)
                    throw new InvalidOperationException("Invalid accessibility path.");
                nint children = OptionalAttribute(node, "AXChildren");
                try
                {
                    if (children == 0 || CFGetTypeID(children) != CFArrayGetTypeID() || index >= CFArrayGetCount(children))
                        throw new InvalidOperationException("Accessibility element disappeared.");
                    nint child = CFRetain(CFArrayGetValueAtIndex(children, index));
                    Release(node);
                    node = child;
                    AXUIElementSetMessagingTimeout(node, 0.25f);
                }
                finally { Release(children); }
            }
            VerifyOwner(node, window.Pid);
            string role = ReadStringAttribute(node, "AXRole");
            string name = ReadStringAttribute(node, "AXTitle");
            nint position = OptionalAttribute(node, "AXPosition"), size = OptionalAttribute(node, "AXSize");
            nint enabled = OptionalAttribute(node, "AXEnabled");
            try
            {
                if (role != "AXButton" || position == 0 || size == 0 ||
                    enabled == 0 || CFGetTypeID(enabled) != CFBooleanGetTypeID() || CFBooleanGetValue(enabled) == 0 ||
                    AXValueGetValue(position, 1, out Point origin) == 0 || AXValueGetValue(size, 2, out Point extent) == 0 ||
                    !double.IsFinite(origin.X) || !double.IsFinite(origin.Y) || !double.IsFinite(extent.X) || !double.IsFinite(extent.Y))
                    throw new InvalidOperationException("Native button is not available.");
                ComputerElement? current = ComputerAccessibility.Create(element.NativePath!, name, role,
                    (int)Math.Floor(origin.X - window.Bounds.X), (int)Math.Floor(origin.Y - window.Bounds.Y),
                    (int)Math.Floor(extent.X), (int)Math.Floor(extent.Y), element.Depth, true,
                    (int)window.Bounds.Width, (int)window.Bounds.Height);
                if (current != element) throw new InvalidOperationException("Background element changed.");
            }
            finally { Release(enabled); Release(size); Release(position); }

            Window[] currentWindows = ListWindows().Where(w => w.Identity == window.Identity).ToArray();
            if (currentWindows.Length != 1 || currentWindows[0] != window ||
                ComputerBackgroundTarget.ProcessStart(target.WindowId) != target.ProcessStartTicks)
                throw new InvalidOperationException("Window identity changed.");
            authorize(window.Application);
            token.ThrowIfCancellationRequested();
            nint press = Key("AXPress");
            try
            {
                if (AXUIElementPerformAction(node, press) != 0)
                    throw new InvalidOperationException("Native button action was not accepted.");
            }
            finally { Release(press); }
            return Task.FromResult(result);
        }
        finally { Release(node); Release(windows); Release(app); }
    }

    private static void VerifyOwner(nint node, int pid)
    {
        string role = ReadStringAttribute(node, "AXRole");
        string subrole = ReadStringAttribute(node, "AXSubrole");
        if (AXUIElementGetPid(node, out int owner) != 0 || owner != pid ||
            role.Contains("password", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("secure", StringComparison.OrdinalIgnoreCase) ||
            subrole.Contains("secure", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Accessibility element owner or role changed.");
    }

    private static bool MatchesBounds(nint node, double x, double y, double width, double height, double tolerance)
    {
        nint position = OptionalAttribute(node, "AXPosition"), size = OptionalAttribute(node, "AXSize");
        try
        {
            return position != 0 && size != 0 &&
                AXValueGetValue(position, 1, out Point origin) != 0 && AXValueGetValue(size, 2, out Point extent) != 0 &&
                Math.Abs(origin.X - x) <= tolerance && Math.Abs(origin.Y - y) <= tolerance &&
                Math.Abs(extent.X - width) <= tolerance && Math.Abs(extent.Y - height) <= tolerance;
        }
        finally { Release(size); Release(position); }
    }

    [DllImport(AX)] private static extern nint AXUIElementCreateApplication(int pid);
    [DllImport(AX)] private static extern int AXUIElementPerformAction(nint element, nint action);
    [DllImport(CF)] private static extern nint CFRetain(nint value);

    private static IReadOnlyList<ComputerElement> ReadAccessibility(Window window, CancellationToken token)
    {
        nint system = AXUIElementCreateSystemWide();
        nint app = 0, root = 0;
        List<ComputerElement> elements = [];
        int visited = 0;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            app = Attribute(system, "AXFocusedApplication");
            if (AXUIElementGetPid(app, out int pid) != 0 || pid != window.Pid)
                throw new InvalidOperationException("Focused application changed.");
            AXUIElementSetMessagingTimeout(app, 0.5f);
            root = Attribute(app, "AXFocusedWindow");
            AXUIElementSetMessagingTimeout(root, 0.5f);
            nint position = OptionalAttribute(root, "AXPosition"), size = OptionalAttribute(root, "AXSize");
            try
            {
                if (position == 0 || size == 0 || AXValueGetValue(position, 1, out Point origin) == 0 ||
                    AXValueGetValue(size, 2, out Point extent) == 0 ||
                    Math.Abs(origin.X - window.Bounds.X) > 2 || Math.Abs(origin.Y - window.Bounds.Y) > 2 ||
                    Math.Abs(extent.X - window.Bounds.Width) > 2 || Math.Abs(extent.Y - window.Bounds.Height) > 2)
                    throw new InvalidOperationException("Accessibility root does not match the approved window.");
            }
            finally { Release(size); Release(position); }
            Visit(root, 0, "0");
            return elements;
        }
        finally { Release(root); Release(app); Release(system); }

        void Visit(nint node, int depth, string path)
        {
            token.ThrowIfCancellationRequested();
            if (node == 0 || depth > ComputerAccessibility.MaxDepth ||
                visited >= ComputerAccessibility.MaxNodes || timer.Elapsed > TimeSpan.FromSeconds(8)) return;
            visited++;
            AXUIElementSetMessagingTimeout(node, 0.25f);
            string role = ReadStringAttribute(node, "AXRole");
            string subrole = ReadStringAttribute(node, "AXSubrole");
            if (role.Contains("secure", StringComparison.OrdinalIgnoreCase) || subrole.Contains("secure", StringComparison.OrdinalIgnoreCase) ||
                role.Contains("password", StringComparison.OrdinalIgnoreCase)) return;
            // Never read AXValue, selected text, help text or descriptions of editable controls.
            string name = ReadStringAttribute(node, "AXTitle");
            nint position = OptionalAttribute(node, "AXPosition"), size = OptionalAttribute(node, "AXSize");
            nint enabled = OptionalAttribute(node, "AXEnabled");
            try
            {
                if (position != 0 && size != 0 && AXValueGetValue(position, 1, out Point origin) != 0 &&
                    AXValueGetValue(size, 2, out Point extent) != 0 &&
                    double.IsFinite(origin.X) && double.IsFinite(origin.Y) && double.IsFinite(extent.X) && double.IsFinite(extent.Y))
                {
                    ComputerElement? element = ComputerAccessibility.Create(path, name, role,
                        (int)Math.Floor(origin.X - window.Bounds.X), (int)Math.Floor(origin.Y - window.Bounds.Y),
                        (int)Math.Floor(extent.X), (int)Math.Floor(extent.Y), depth,
                        enabled != 0 && CFGetTypeID(enabled) == CFBooleanGetTypeID() && CFBooleanGetValue(enabled) != 0,
                        (int)window.Bounds.Width, (int)window.Bounds.Height);
                    if (element is not null) elements.Add(element);
                }
            }
            finally { Release(enabled); Release(size); Release(position); }
            if (depth == ComputerAccessibility.MaxDepth) return;
            nint children = OptionalAttribute(node, "AXChildren");
            try
            {
                if (children == 0 || CFGetTypeID(children) != CFArrayGetTypeID()) return;
                nint count = CFArrayGetCount(children);
                for (nint i = 0; i < count && i < ComputerAccessibility.MaxNodes && visited < ComputerAccessibility.MaxNodes &&
                    timer.Elapsed <= TimeSpan.FromSeconds(8); i++)
                    Visit(CFArrayGetValueAtIndex(children, i), depth + 1, path + "." + i);
            }
            finally { Release(children); }
        }
    }

    private static string ReadStringAttribute(nint node, string name)
    {
        nint value = OptionalAttribute(node, name);
        try { return value != 0 && CFGetTypeID(value) == CFStringGetTypeID() ? StringValue(value) : ""; }
        finally { Release(value); }
    }

    private static nint OptionalAttribute(nint node, string name)
    {
        nint key = Key(name);
        try { return AXUIElementCopyAttributeValue(node, key, out nint value) == 0 ? value : 0; }
        finally { Release(key); }
    }

    private static Window FocusedWindow()
    {
        nint system = AXUIElementCreateSystemWide();
        if (system == 0) throw new InvalidOperationException("Cannot access the interactive desktop.");
        nint app = 0, focused = 0, position = 0, size = 0;
        try
        {
            app = Attribute(system, "AXFocusedApplication");
            if (AXUIElementGetPid(app, out int pid) != 0 || pid <= 0 || pid == Environment.ProcessId)
                throw new InvalidOperationException("No separate foreground application.");
            AXUIElementSetMessagingTimeout(app, 1.5f);
            focused = Attribute(app, "AXFocusedWindow");
            AXUIElementSetMessagingTimeout(focused, 1.5f);
            position = Attribute(focused, "AXPosition");
            size = Attribute(focused, "AXSize");
            if (AXValueGetValue(position, 1, out Point origin) == 0 || AXValueGetValue(size, 2, out Point extent) == 0)
                throw new InvalidOperationException("Cannot verify the focused window bounds.");
            Window[] matches = ListWindows().Where(w => w.Pid == pid &&
                Math.Abs(w.Bounds.X - origin.X) <= 2 && Math.Abs(w.Bounds.Y - origin.Y) <= 2 &&
                Math.Abs(w.Bounds.Width - extent.X) <= 2 && Math.Abs(w.Bounds.Height - extent.Y) <= 2).ToArray();
            if (matches.Length != 1 || matches[0].Bounds.Width is < 1 or > 8192 || matches[0].Bounds.Height is < 1 or > 8192)
                throw new InvalidOperationException("Cannot uniquely identify the focused macOS window.");
            return matches[0];
        }
        finally { Release(size); Release(position); Release(focused); Release(app); Release(system); }
    }

    private static List<Window> ListWindows()
    {
        nint list = CGWindowListCopyWindowInfo(1 | 16, 0);
        if (list == 0) throw new InvalidOperationException("Window enumeration is unavailable.");
        try
        {
            List<Window> windows = [];
            nint count = CFArrayGetCount(list);
            for (nint i = 0; i < count; i++)
            {
                nint item = CFArrayGetValueAtIndex(list, i);
                long id = Number(item, "kCGWindowNumber");
                long pid = Number(item, "kCGWindowOwnerPID");
                nint bounds = Value(item, "kCGWindowBounds");
                if (id <= 0 || id > uint.MaxValue || pid <= 0 || pid > int.MaxValue || bounds == 0 ||
                    CGRectMakeWithDictionaryRepresentation(bounds, out Rect rect) == 0) continue;
                windows.Add(new Window((uint)id, (int)pid,
                    StringValue(Value(item, "kCGWindowOwnerName")), StringValue(Value(item, "kCGWindowName")), rect));
            }
            return windows;
        }
        finally { Release(list); }
    }

    private static nint Attribute(nint element, string name)
    {
        nint key = Key(name);
        try
        {
            if (AXUIElementCopyAttributeValue(element, key, out nint value) != 0 || value == 0)
                throw new InvalidOperationException($"Accessibility could not verify {name}.");
            return value;
        }
        finally { Release(key); }
    }

    private static nint Key(string name) => CFStringCreateWithCString(0, name, 0x08000100);
    private static nint Value(nint item, string name)
    {
        nint key = Key(name);
        try { return CFDictionaryGetValue(item, key); }
        finally { Release(key); }
    }
    private static long Number(nint item, string name)
    {
        nint value = Value(item, name);
        return value != 0 && CFNumberGetValue(value, 4, out long number) != 0 ? number : 0;
    }
    private static string StringValue(nint value)
    {
        if (value == 0) return "";
        byte[] bytes = new byte[4096];
        if (CFStringGetCString(value, bytes, bytes.Length, 0x08000100) == 0) return "";
        int end = Array.IndexOf(bytes, (byte)0);
        return Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end);
    }

    private static Point Cursor()
    {
        nint ev = CGEventCreate(0);
        if (ev == 0) throw new InvalidOperationException("Cannot read pointer position.");
        try { return CGEventGetLocation(ev); }
        finally { Release(ev); }
    }
    private static void PostMouse(uint type, Point point, uint button, int clicks)
    {
        nint ev = CGEventCreateMouseEvent(0, type, point, button);
        if (ev == 0) throw new InvalidOperationException("Cannot allocate mouse event.");
        CGEventSetIntegerValueField(ev, 1, clicks);
        Post(ev);
    }
    private static void Post(nint ev)
    {
        if (ev == 0) throw new InvalidOperationException("Cannot allocate input event.");
        try { CGEventSetFlags(ev, 0); CGEventPost(0, ev); }
        finally { Release(ev); }
    }
    private static void Release(nint value) { if (value != 0) CFRelease(value); }

    [DllImport(AX)] private static extern byte AXIsProcessTrusted();
    [DllImport(AX)] private static extern nint AXUIElementCreateSystemWide();
    [DllImport(AX)] private static extern int AXUIElementCopyAttributeValue(nint element, nint attribute, out nint value);
    [DllImport(AX)] private static extern int AXUIElementGetPid(nint element, out int pid);
    [DllImport(AX)] private static extern int AXUIElementSetMessagingTimeout(nint element, float seconds);
    [DllImport(AX)] private static extern byte AXValueGetValue(nint value, int type, out Point result);
    [DllImport(CG)] private static extern byte CGPreflightScreenCaptureAccess();
    [DllImport(CG)] private static extern byte CGPreflightPostEventAccess();
    [DllImport(CG)] private static extern nint CGWindowListCopyWindowInfo(uint options, uint relativeWindow);
    [DllImport(CG)] private static extern byte CGRectMakeWithDictionaryRepresentation(nint dictionary, out Rect rect);
    [DllImport(CG)] private static extern nint CGEventCreate(nint source);
    [DllImport(CG)] private static extern Point CGEventGetLocation(nint ev);
    [DllImport(CG)] private static extern ulong CGEventSourceFlagsState(int source);
    [DllImport(CG)] private static extern byte CGEventSourceButtonState(int source, uint button);
    [DllImport(CG)] private static extern nint CGEventCreateMouseEvent(nint source, uint type, Point point, uint button);
    [DllImport(CG)] private static extern nint CGEventCreateKeyboardEvent(nint source, ushort key, byte down);
    [DllImport(CG)] private static extern nint CGEventCreateScrollWheelEvent2(nint source, uint units, uint count, int wheel1, int wheel2, int wheel3);
    [DllImport(CG)] private static extern void CGEventKeyboardSetUnicodeString(nint ev, nuint length, nint text);
    [DllImport(CG)] private static extern void CGEventSetIntegerValueField(nint ev, uint field, long value);
    [DllImport(CG)] private static extern void CGEventSetFlags(nint ev, ulong flags);
    [DllImport(CG)] private static extern void CGEventPost(uint location, nint ev);
    [DllImport(CF)] private static extern nuint CFGetTypeID(nint value);
    [DllImport(CF)] private static extern nuint CFStringGetTypeID();
    [DllImport(CF)] private static extern nuint CFArrayGetTypeID();
    [DllImport(CF)] private static extern nuint CFBooleanGetTypeID();
    [DllImport(CF)] private static extern byte CFBooleanGetValue(nint value);
    [DllImport(CF)] private static extern void CFRelease(nint value);
    [DllImport(CF)] private static extern nint CFArrayGetCount(nint array);
    [DllImport(CF)] private static extern nint CFArrayGetValueAtIndex(nint array, nint index);
    [DllImport(CF)] private static extern nint CFDictionaryGetValue(nint dictionary, nint key);
    [DllImport(CF)] private static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(CF)] private static extern byte CFStringGetCString(nint value, [Out] byte[] buffer, nint size, uint encoding);
    [DllImport(CF)] private static extern byte CFNumberGetValue(nint number, int type, out long value);
}
