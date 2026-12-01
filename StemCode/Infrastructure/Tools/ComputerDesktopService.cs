using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

internal sealed class ComputerDesktopService : IComputerDesktopService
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
            return await _backend.ExecuteAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new PlatformNotSupportedException("The required local desktop integration API is unavailable.", ex);
        }
        finally { Gate.Release(); }
    }

    private sealed class UnsupportedBackend : IComputerDesktopService
    {
        public Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken cancellationToken)
            => throw new PlatformNotSupportedException("Computer tools require an interactive Windows, Linux X11/Wayland, or macOS desktop.");
    }
}
