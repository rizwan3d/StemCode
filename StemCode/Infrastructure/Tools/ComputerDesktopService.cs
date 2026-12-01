using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

internal sealed class ComputerDesktopService(IUserDataPathProvider paths) : IComputerDesktopService
{
    private readonly IComputerDesktopService _backend = OperatingSystem.IsWindows()
        ? new WindowsComputerDesktopService()
        : OperatingSystem.IsLinux() ? (WaylandComputerDesktopService.IsWayland(
            Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            ? new WaylandComputerDesktopService() : new LinuxComputerDesktopService())
        : OperatingSystem.IsMacOS() ? new MacComputerDesktopService()
        : new UnsupportedBackend();

    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            // File-share exclusion coordinates independent StemCode processes for this user.
            string directory = Path.GetDirectoryName(paths.GetConfigurationFilePath())!;
            Directory.CreateDirectory(directory);
            using FileStream lease = AcquireLease(Path.Combine(directory, "computer-action.lock"));
            if (request.Action == "wait")
            {
                if (request.DurationMs is < 100 or > 5000)
                    throw new ArgumentException("Wait must be between 100 and 5000 milliseconds.");
                ComputerDesktopResult before = await _backend.ExecuteAsync(new ComputerDesktopRequest("inspect"), cancellationToken);
                if (!before.WindowInputSupported || before.WindowId != request.WindowId)
                    throw new InvalidOperationException("The approved window is not available.");
                await Task.Delay(request.DurationMs, cancellationToken);
                ComputerDesktopResult after = await _backend.ExecuteAsync(new ComputerDesktopRequest("inspect"), cancellationToken);
                if (after.WindowId != before.WindowId || after.Width != before.Width || after.Height != before.Height)
                    throw new InvalidOperationException("Window identity or dimensions changed during the wait.");
                return after with { Action = "wait" };
            }
            return await _backend.ExecuteAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new PlatformNotSupportedException("The required local desktop integration API is unavailable.", ex);
        }
        finally { Gate.Release(); }
    }

    internal static FileStream AcquireLease(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex)
        {
            throw new InvalidOperationException("Another StemCode process is using computer integration, or the desktop action lock is unavailable.", ex);
        }
    }

    private sealed class UnsupportedBackend : IComputerDesktopService
    {
        public Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken cancellationToken)
            => throw new PlatformNotSupportedException("Computer tools require an interactive Windows, Linux X11/Wayland, or macOS desktop.");
    }
}
