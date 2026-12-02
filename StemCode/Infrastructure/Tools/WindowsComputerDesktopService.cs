using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

// Local interactive desktop only. No network listener, process launch, or arbitrary commands.
internal sealed class WindowsComputerDesktopService : IComputerDesktopService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
            throw new PlatformNotSupportedException("Computer tools require an interactive Windows desktop.");

        await Gate.WaitAsync(cancellationToken);
        try
        {
            // Give the user a short, cancellable opportunity to return focus to the intended application.
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return ExecuteWindows(request, cancellationToken);
        }
        finally
        {
            Gate.Release();
        }
    }

    internal async Task<ComputerDesktopResult> PressBackgroundAsync(ComputerBackgroundTarget target, ComputerElement element,
        Action<string> authorize, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive)
            throw new PlatformNotSupportedException("An interactive Windows desktop is required.");
        await Gate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            nint previousDpi = SetThreadDpiAwarenessContext(new nint(-4));
            if (previousDpi == 0) throw new InvalidOperationException("Unable to verify desktop coordinates.");
            ComputerDesktopResult result;
            Rect bounds;
            try
            {
                ulong handle = ulong.Parse(target.WindowId.Split(':')[1], CultureInfo.InvariantCulture);
                nint window = new(unchecked((long)handle));
                if (window == 0 || IsIconic(window) || !IsWindowVisible(window) || !GetWindowRect(window, out bounds))
                    throw new InvalidOperationException("Approved window is no longer visible.");
                GetWindowThreadProcessId(window, out uint pid);
                using Process process = Process.GetProcessById(checked((int)pid));
                StringBuilder title = new(512);
                GetWindowText(window, title, title.Capacity);
                result = new("background_press", bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                    -1, -1, FormattableString.Invariant($"{pid}:{handle}"), title.ToString(), process.ProcessName);
                target.Verify(result);
                authorize(result.Application);
            }
            finally { SetThreadDpiAwarenessContext(previousDpi); }
            token.ThrowIfCancellationRequested();
            await ComputerAccessibility.InvokeWindowsButtonAsync(target, element, bounds.Left, bounds.Top, token);
            return result;
        }
        finally { Gate.Release(); }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    private static ComputerDesktopResult ExecuteWindows(ComputerDesktopRequest request, CancellationToken cancellationToken)
    {
        // Keep screenshot pixels and pointer coordinates in the same DPI coordinate space.
        nint previousDpi = SetThreadDpiAwarenessContext(new nint(-4));
        if (previousDpi == 0)
            throw new InvalidOperationException("Unable to establish physical desktop coordinates.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            nint window = GetForegroundWindow();
            if (window == 0 || !GetWindowRect(window, out Rect bounds) || IsIconic(window))
                throw new InvalidOperationException("No usable foreground window. Focus the intended application and inspect again.");

            GetWindowThreadProcessId(window, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId)
                throw new InvalidOperationException("Select a separate application window.");
            string windowId = FormattableString.Invariant($"{pid}:{unchecked((ulong)window.ToInt64())}");
            if (request.Action != "inspect" && !string.Equals(request.WindowId, windowId, StringComparison.Ordinal))
                throw new InvalidOperationException("Foreground window changed. No action was performed. Inspect the intended window again.");

            string application;
            using (Process process = Process.GetProcessById(checked((int)pid)))
                application = process.ProcessName;
            request.AuthorizeApplication?.Invoke(application);
            StringBuilder title = new(512);
            GetWindowText(window, title, title.Capacity);
            int width = checked(bounds.Right - bounds.Left);
            int height = checked(bounds.Bottom - bounds.Top);
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
                throw new InvalidOperationException("Window dimensions exceed the supported limit.");

            if (!GetCursorPos(out Point cursor))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            byte[]? screenshot = null;
            string originalAction = request.Action;
            IReadOnlyList<ComputerElement>? elements = null;
            if (request.Action is "tree" or "element_click")
            {
                elements = Task.Run(() => ComputerAccessibility.WindowsAsync(unchecked((ulong)window.ToInt64()), pid,
                    bounds.Left, bounds.Top, width, height, cancellationToken), cancellationToken).GetAwaiter().GetResult();
                VerifyForeground(window);
                if (!GetWindowRect(window, out Rect current) || current.Left != bounds.Left || current.Top != bounds.Top ||
                    current.Right != bounds.Right || current.Bottom != bounds.Bottom)
                    throw new InvalidOperationException("Window geometry changed during accessibility inspection.");
                if (request.Action == "element_click")
                {
                    (int x, int y) = ComputerAccessibility.Resolve(elements, request);
                    request = request with { Action = "click", X = x, Y = y };
                    elements = null;
                }
            }
            if (request.Action is not ("inspect" or "screenshot" or "zoom" or "tree"))
            {
                VerifyForeground(window);
                // Prevent a held modifier from turning plain input into an unintended shortcut.
                foreach (int modifier in new[] { 0x01, 0x02, 0x04, 0x10, 0x11, 0x12, 0x5B, 0x5C })
                    if ((GetAsyncKeyState(modifier) & 0x8000) != 0)
                        throw new InvalidOperationException("Release mouse buttons and keyboard modifiers before approving input.");
            }

            switch (request.Action)
            {
                case "inspect":
                case "tree":
                    break;
                case "screenshot":
                case "zoom":
                    screenshot = Capture(window, width, height, request, cancellationToken);
                    VerifyForeground(window);
                    break;
                case "drag":
                    ComputerDrag.Validate(request, width, height);
                    Point start = new() { X = bounds.Left + request.StartX, Y = bounds.Top + request.StartY };
                    Point finish = new() { X = bounds.Left + request.X, Y = bounds.Top + request.Y };
                    VerifyPoint(window, start);
                    VerifyPoint(window, finish);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!SetCursorPos(start.X, start.Y))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    VerifyPoint(window, start);
                    try
                    {
                        Send([Mouse(0x0002)]);
                        foreach ((int x, int y) in ComputerDrag.Steps(request))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!GetWindowRect(window, out Rect currentBounds) ||
                                currentBounds.Left != bounds.Left || currentBounds.Top != bounds.Top ||
                                currentBounds.Right != bounds.Right || currentBounds.Bottom != bounds.Bottom)
                                throw new InvalidOperationException("Window geometry changed during drag.");
                            Point next = new() { X = bounds.Left + x, Y = bounds.Top + y };
                            VerifyPoint(window, next);
                            if (!SetCursorPos(next.X, next.Y))
                                throw new Win32Exception(Marshal.GetLastWin32Error());
                            Thread.Sleep(25);
                        }
                        VerifyPoint(window, finish);
                    }
                    finally
                    {
                        // Release our button even if cancellation or a focus change interrupts the drag.
                        Send([Mouse(0x0004)]);
                    }
                    cursor = finish;
                    break;
                case "move":
                case "click":
                case "right_click":
                case "middle_click":
                case "double_click":
                case "triple_click":
                case "scroll":
                    if (request.X < 0 || request.Y < 0 || request.X >= width || request.Y >= height)
                        throw new ArgumentException("Pointer coordinates must lie inside the approved window.");
                    Point target = new() { X = checked(bounds.Left + request.X), Y = checked(bounds.Top + request.Y) };
                    VerifyPoint(window, target);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!SetCursorPos(target.X, target.Y))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (!GetCursorPos(out Point actual) || actual.X != target.X || actual.Y != target.Y)
                        throw new InvalidOperationException("Pointer did not reach the requested coordinates.");
                    VerifyPoint(window, target);
                    switch (request.Action)
                    {
                        case "click":
                            Send([Mouse(0x0002), Mouse(0x0004)]);
                            break;
                        case "right_click":
                            Send([Mouse(0x0008), Mouse(0x0010)]);
                            break;
                        case "middle_click":
                            Send([Mouse(0x0020), Mouse(0x0040)]);
                            break;
                        case "double_click":
                        case "triple_click":
                            int count = request.Action == "double_click" ? 2 : 3;
                            for (int i = 0; i < count; i++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                VerifyPoint(window, target);
                                Send([Mouse(0x0002), Mouse(0x0004)]);
                            }
                            break;
                        case "scroll":
                            if (request.Amount is < 1 or > 10 || request.Direction is not ("up" or "down" or "left" or "right"))
                                throw new ArgumentException("Invalid scroll direction or amount.");
                            uint flag = request.Direction is "left" or "right" ? 0x1000u : 0x0800u;
                            int delta = request.Amount * 120 * (request.Direction is "down" or "left" ? -1 : 1);
                            Send([Mouse(flag, unchecked((uint)delta))]);
                            break;
                    }
                    cursor = target;
                    break;
                case "key":
                    ushort key = request.Key switch
                    {
                        "enter" => 0x0D, "escape" => 0x1B, "tab" => 0x09,
                        "backspace" => 0x08, "delete" => 0x2E, "left" => 0x25,
                        "right" => 0x27, "up" => 0x26, "down" => 0x28,
                        "home" => 0x24, "end" => 0x23, "page_up" => 0x21,
                        "page_down" => 0x22, "space" => 0x20,
                        _ => throw new ArgumentException("Unsupported navigation key.")
                    };
                    uint extended = key is >= 0x21 and <= 0x28 or 0x2E ? 1u : 0u;
                    VerifyForeground(window);
                    cancellationToken.ThrowIfCancellationRequested();
                    Send([Keyboard(key, 0, extended), Keyboard(key, 0, extended | 2)]);
                    break;
                case "type":
                    if (string.IsNullOrEmpty(request.Text) || request.Text.Length > 256 || request.Text.Any(char.IsControl))
                        throw new ArgumentException("Invalid plain text input.");
                    List<Input> inputs = [];
                    foreach (char character in request.Text)
                    {
                        inputs.Add(Keyboard(0, character, 4));
                        inputs.Add(Keyboard(0, character, 6));
                    }
                    VerifyForeground(window);
                    cancellationToken.ThrowIfCancellationRequested();
                    Send(inputs.ToArray());
                    break;
                default:
                    throw new ArgumentException("Unsupported computer action.");
            }
            return new ComputerDesktopResult(originalAction, width, height, cursor.X - bounds.Left, cursor.Y - bounds.Top,
                windowId, title.ToString(), application, screenshot, Elements: elements);
        }
        finally
        {
            SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private static void VerifyForeground(nint window)
    {
        if (GetForegroundWindow() != window)
            throw new InvalidOperationException("The approved window is no longer focused. No further action was performed.");
    }

    private static void VerifyPoint(nint window, Point point)
    {
        VerifyForeground(window);
        nint hit = WindowFromPoint(point);
        if (hit == 0 || GetAncestor(hit, 2) != window)
            throw new InvalidOperationException("The target point is covered by a different window or is not visible.");
    }

    private static byte[] Capture(nint window, int width, int height, ComputerDesktopRequest request, CancellationToken cancellationToken)
    {
        if ((long)width * height > ComputerImageTransform.MaxSourcePixels)
            throw new InvalidOperationException("Resize the window below 24 million source pixels before capturing it.");
        nint screen = GetDC(0);
        if (screen == 0)
            throw new InvalidOperationException("Unable to allocate a display context.");
        nint memory = 0, bitmap = 0, previous = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == 0)
                throw new InvalidOperationException("Unable to allocate a capture context.");
            int byteCount = checked(width * height * 4);
            BitmapHeader header = new()
            {
                Size = 40, Width = width, Height = -height, Planes = 1,
                BitCount = 32, SizeImage = (uint)byteCount
            };
            bitmap = CreateDIBSection(screen, ref header, 0, out nint pixels, 0, 0);
            if (bitmap == 0 || pixels == 0)
                throw new InvalidOperationException("Unable to allocate screenshot pixels.");
            previous = SelectObject(memory, bitmap);
            if (previous == 0 || previous == new nint(-1))
                throw new InvalidOperationException("Unable to select the screenshot bitmap.");

            VerifyForeground(window);
            // Ask only the approved window to render. Never fall back to capturing other windows or the full desktop.
            // A bounded window message avoids waiting indefinitely on an unresponsive application.
            nint sent = SendMessageTimeout(window, 0x0317, memory, new nint(0x1E),
                0x0002, 1500, out _);
            if (sent == 0 || !GdiFlush())
                throw new InvalidOperationException("The application did not render its window in time.");
            cancellationToken.ThrowIfCancellationRequested();
            VerifyForeground(window);
            byte[] bytes = new byte[byteCount];
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            return ComputerImageTransform.FromPixels(bytes, width, height, request, width, height);
        }
        finally
        {
            if (previous != 0 && previous != new nint(-1))
                SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    private static Input Mouse(uint flags, uint data = 0) => new()
    {
        Type = 0, Data = new InputData { Mouse = new MouseInput { Flags = flags, MouseData = data } }
    };

    private static Input Keyboard(ushort key, ushort scan, uint flags) => new()
    {
        Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Key = key, Scan = scan, Flags = flags } }
    };

    private static void Send(Input[] inputs)
    {
        uint count = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (count != (uint)inputs.Length)
            throw new InvalidOperationException("Windows accepted only part or none of the requested input. Inspect the desktop before retrying.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputData Data; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int X, Y; public uint MouseData, Flags, Time; public nuint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public nuint ExtraInfo; }

    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder title, int length);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint dc);
}
