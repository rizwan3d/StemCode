using System.Text;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

internal static class ComputerClipboard
{
    internal const int MaxCharacters = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string Validate(string value)
    {
        if (value.Length > MaxCharacters || value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new ArgumentException("Clipboard supports at most 4096 characters of plain text.");
        if (value.StartsWith("{\\rtf", StringComparison.Ordinal) || value.StartsWith("%!PS", StringComparison.Ordinal))
            throw new ArgumentException("Clipboard rich-text and PostScript formats are not supported.");
        _ = StrictUtf8.GetByteCount(value);
        return value;
    }

    internal static async Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken token)
    {
        bool read = request.Action == "clipboard_read";
        string? text = read ? null : Validate(request.Text ?? throw new ArgumentException("Clipboard text is required."));
        if (!Environment.UserInteractive || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_TTY")))
            throw new PlatformNotSupportedException("Clipboard requires a local interactive desktop.");

        byte[] output;
        if (OperatingSystem.IsWindows())
        {
            string path = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            string script = read ? WindowsRead : WindowsWrite;
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            output = await ComputerProcess.RunAsync(path, ["-NoLogo", "-NoProfile", "-NonInteractive", "-STA", "-EncodedCommand", encoded],
                16_384, token, text is null ? null : Convert.ToBase64String(StrictUtf8.GetBytes(text)));
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (!read && (text!.StartsWith("{\\rtf", StringComparison.Ordinal) || text.StartsWith("%!PS", StringComparison.Ordinal)))
                throw new ArgumentException("Clipboard rich-text and PostScript formats are not supported.");
            output = await ComputerProcess.RunAsync(read ? "/usr/bin/pbpaste" : "/usr/bin/pbcopy",
                read ? ["-Prefer", "txt"] : [], 16_384, token, text);
        }
        else if (OperatingSystem.IsLinux())
        {
            bool wayland = WaylandComputerDesktopService.IsWayland(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"),
                Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            if (wayland)
                output = await ComputerProcess.RunAsync(ComputerProcess.FindSystemExecutable(read ? "wl-paste" : "wl-copy"),
                    read ? ["--no-newline", "--type", "text/plain;charset=utf-8"] : ["--type", "text/plain;charset=utf-8"],
                    16_384, token, text);
            else if (LinuxComputerDesktopService.IsLocalX11(Environment.GetEnvironmentVariable("DISPLAY"),
                Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                output = await ComputerProcess.RunAsync(ComputerProcess.FindSystemExecutable("xclip"),
                    read ? ["-selection", "clipboard", "-out", "-target", "UTF8_STRING"] :
                    ["-selection", "clipboard", "-in", "-target", "UTF8_STRING", "-silent"], 16_384, token, text);
            else
                throw new PlatformNotSupportedException("Clipboard requires a local X11 or Wayland session.");
        }
        else throw new PlatformNotSupportedException("Clipboard is unavailable on this platform.");

        string? result = read ? Validate(StrictUtf8.GetString(output)) : null;
        return new ComputerDesktopResult(request.Action, 0, 0, -1, -1, "", "", "System clipboard",
            Backend: "clipboard", WindowInputSupported: false, ClipboardText: result);
    }

    private const string WindowsRead = """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Windows.Forms
        if ([Windows.Forms.Clipboard]::ContainsText([Windows.Forms.TextDataFormat]::UnicodeText)) {
            $text = [Windows.Forms.Clipboard]::GetText([Windows.Forms.TextDataFormat]::UnicodeText)
            if ($text.Length -gt 4096) { throw 'Clipboard exceeds the text limit' }
            $bytes = [Text.Encoding]::UTF8.GetBytes($text)
            $stream = [Console]::OpenStandardOutput()
            $stream.Write($bytes, 0, $bytes.Length)
        }
        """;

    private const string WindowsWrite = """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Windows.Forms
        $text = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::In.ReadToEnd()))
        if ($text.Length -eq 0 -or $text.Length -gt 4096) { throw 'Invalid clipboard text' }
        [Windows.Forms.Clipboard]::SetText($text, [Windows.Forms.TextDataFormat]::UnicodeText)
        """;
}
