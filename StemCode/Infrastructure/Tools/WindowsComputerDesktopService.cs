using System.ComponentModel;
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

    private static ComputerDesktopResult ExecuteWindows(ComputerDesktopRequest request, CancellationToken cancellationToken)
    {
        // Keep screenshot pixels and pointer coordinates in the same DPI coordinate space.
        nint previousDpi = SetThreadDpiAwarenessContext(new nint(-4));
        if (previousDpi == 0)
            throw new InvalidOperationException("Unable to establish physical desktop coordinates.");
        try
        {
            int width = GetSystemMetrics(0);
            int height = GetSystemMetrics(1);
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192 ||
                (long)width * height > 32_000_000)
                throw new InvalidOperationException("Primary desktop dimensions are unavailable or exceed the supported limit.");

            cancellationToken.ThrowIfCancellationRequested();
            if (!GetCursorPos(out Point cursor))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            string? screenshot = null;
            switch (request.Action)
            {
                case "inspect":
                    break;
                case "screenshot":
                    screenshot = Capture(width, height, cancellationToken);
                    break;
                case "move":
                case "click":
                    if (request.X < 0 || request.Y < 0 || request.X >= width || request.Y >= height)
                        throw new ArgumentException("Pointer coordinates must lie inside the primary desktop.");
                    if (!SetCursorPos(request.X, request.Y))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (request.Action == "click")
                    {
                        if (!GetCursorPos(out Point actual) || actual.X != request.X || actual.Y != request.Y)
                            throw new InvalidOperationException("Pointer did not reach the requested coordinates.");
                        Send([Mouse(0x0002), Mouse(0x0004)]);
                    }
                    cursor = new Point { X = request.X, Y = request.Y };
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
                    Send(inputs.ToArray());
                    break;
                default:
                    throw new ArgumentException("Unsupported computer action.");
            }
            return new ComputerDesktopResult(request.Action, width, height, cursor.X, cursor.Y, screenshot);
        }
        finally
        {
            SetThreadDpiAwarenessContext(previousDpi);
        }
    }

    private static string Capture(int width, int height, CancellationToken cancellationToken)
    {
        nint screen = GetDC(0);
        if (screen == 0)
            throw new InvalidOperationException("Unable to access the desktop.");
        nint memory = 0, bitmap = 0, previous = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == 0)
                throw new InvalidOperationException("Unable to allocate a desktop capture context.");
            int byteCount = checked(width * height * 4);
            BitmapHeader header = new()
            {
                Size = 40, Width = width, Height = height, Planes = 1,
                BitCount = 32, SizeImage = (uint)byteCount
            };
            bitmap = CreateDIBSection(screen, ref header, 0, out nint pixels, 0, 0);
            if (bitmap == 0 || pixels == 0)
                throw new InvalidOperationException("Unable to allocate desktop screenshot pixels.");
            previous = SelectObject(memory, bitmap);
            if (previous == 0 || previous == new nint(-1))
                throw new InvalidOperationException("Unable to select the screenshot bitmap.");
            if (!BitBlt(memory, 0, 0, width, height, screen, 0, 0, 0x00CC0020))
                throw new InvalidOperationException("Desktop screenshot capture failed.");

            if (!GdiFlush())
                throw new InvalidOperationException("Desktop screenshot synchronization failed.");
            byte[] bytes = new byte[byteCount];
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(Path.GetTempPath(), $"stemcode-computer-{Guid.NewGuid():N}.bmp");
            bool created = false;
            try
            {
                using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                using BinaryWriter writer = new(stream);
                writer.Write((ushort)0x4D42);
                writer.Write(checked(54 + byteCount));
                writer.Write(0);
                writer.Write(54);
                writer.Write(40);
                writer.Write(width);
                writer.Write(height);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(0);
                writer.Write(byteCount);
                writer.Write(0);
                writer.Write(0);
                writer.Write(0);
                writer.Write(0);
                writer.Write(bytes);
                return path;
            }
            catch
            {
                // Remove a partially written screenshot when possible.
                if (created)
                {
                    try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
                throw;
            }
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

    private static Input Mouse(uint flags) => new()
    {
        Type = 0, Data = new InputData { Mouse = new MouseInput { Flags = flags } }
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
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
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
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint source, int sx, int sy, uint operation);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint dc);
}
