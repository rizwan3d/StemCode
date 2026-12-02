using System.Diagnostics;
using System.Text;

namespace StemCode.Infrastructure.Tools;

// Fixed executable paths and discrete arguments only. Never invoke a shell or trust a workspace executable.
internal static class ComputerProcess
{
    internal static string FindSystemExecutable(string name)
    {
        if (name is not ("xdotool" or "import" or "magick" or "python3" or "xclip" or "wl-copy" or "wl-paste"))
            throw new ArgumentException("Unknown desktop helper.");
        foreach (string directory in new[] { "/usr/bin", "/bin", "/run/current-system/sw/bin" })
        {
            string path = Path.Combine(directory, name);
            if (File.Exists(path)) return path;
        }
        throw new InvalidOperationException($"Required system desktop helper is not installed: {name}.");
    }

    internal static async Task<byte[]> RunAsync(string executable, IReadOnlyList<string> arguments,
        int maxBytes, CancellationToken cancellationToken, string? standardInput = null, int timeoutSeconds = 12)
    {
        if (!File.Exists(executable))
            throw new InvalidOperationException($"Required desktop helper is not installed: {executable}.");

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        ProcessStartInfo info = new(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null, CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        if (standardInput is not null) info.StandardInputEncoding = new UTF8Encoding(false);
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start desktop helper.");
        try
        {
            Task<byte[]> output = ReadBoundedAsync(process.StandardOutput.BaseStream, maxBytes, timeout.Token);
            Task<byte[]> error = ReadBoundedAsync(process.StandardError.BaseStream, 16_384, timeout.Token);
            // Stop a helper promptly if either output stream exceeds its limit.
            _ = output.ContinueWith(_ => timeout.Cancel(), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _ = error.ContinueWith(_ => timeout.Cancel(), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (standardInput is not null)
            {
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }
            await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Desktop helper failed ({Path.GetFileName(executable)}, exit {process.ExitCode}).");
            return await output;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("Desktop helper timed out; inspect before retrying.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
    }

    internal static async Task<string> TextAsync(string executable, IReadOnlyList<string> args, CancellationToken token, string? input = null)
        => Encoding.UTF8.GetString(await RunAsync(executable, args, 32_768, token, input)).Trim();

    private static async Task<byte[]> ReadBoundedAsync(Stream input, int maxBytes, CancellationToken token)
    {
        using MemoryStream output = new();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int count = await input.ReadAsync(buffer.AsMemory(), token);
            if (count == 0) return output.ToArray();
            if (output.Length + count > maxBytes)
                throw new InvalidOperationException("Desktop helper output exceeds the supported limit.");
            output.Write(buffer, 0, count);
        }
    }
}
