using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

internal sealed class ComputerDesktopService(IComputerSessionControls sessions, IComputerApplicationPolicy applications) : IComputerDesktopService
{
    private readonly IComputerDesktopService _backend = OperatingSystem.IsWindows()
        ? new WindowsComputerDesktopService()
        : OperatingSystem.IsLinux() ? (WaylandComputerDesktopService.IsWayland(
            Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            ? new WaylandComputerDesktopService() : new LinuxComputerDesktopService())
        : OperatingSystem.IsMacOS() ? new MacComputerDesktopService()
        : new UnsupportedBackend();

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private ComputerBackgroundTarget? _background;

    public async Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            using IDisposable lease = sessions.BeginAction(request.SessionId);
            request = request with { AuthorizeApplication = applications.Authorize };
            if (request.Action == "background_press")
            {
                ComputerBackgroundTarget target = _background ??
                    throw new InvalidOperationException("Approve a foreground accessibility tree before requesting background control.");
                // A tree authorizes no future operation by itself; each press requires its own consent.
                // Consume the snapshot even when a press fails, to avoid blind retries.
                _background = null;
                ComputerElement element = target.Resolve(request, DateTimeOffset.UtcNow);
                applications.AuthorizeBackground(target.Application);
                return _backend switch
                {
                    WindowsComputerDesktopService windows => await windows.PressBackgroundAsync(target, element, applications.AuthorizeBackground, cancellationToken),
                    MacComputerDesktopService mac => await mac.PressBackgroundAsync(target, element, applications.AuthorizeBackground, cancellationToken),
                    LinuxComputerDesktopService linux => await linux.PressBackgroundAsync(target, element, applications.AuthorizeBackground, cancellationToken),
                    _ => throw new PlatformNotSupportedException("Verified background invocation is unavailable on this desktop.")
                };
            }
            // Invalidate on every intervening desktop operation, including a failed tree request.
            _background = null;
            if (request.Action is "clipboard_read" or "clipboard_write")
            {
                applications.Authorize(null);
                return await ComputerClipboard.ExecuteAsync(request, cancellationToken);
            }
            if (request.Action == "wait")
            {
                if (request.DurationMs is < 100 or > 5000)
                    throw new ArgumentException("Wait must be between 100 and 5000 milliseconds.");
                ComputerDesktopResult before = await _backend.ExecuteAsync(request with { Action = "inspect" }, cancellationToken);
                if (!before.WindowInputSupported || before.WindowId != request.WindowId)
                    throw new InvalidOperationException("The approved window is not available.");
                await Task.Delay(request.DurationMs, cancellationToken);
                ComputerDesktopResult after = await _backend.ExecuteAsync(request with { Action = "inspect" }, cancellationToken);
                if (after.WindowId != before.WindowId || after.Width != before.Width || after.Height != before.Height)
                    throw new InvalidOperationException("Window identity or dimensions changed during the wait.");
                return after with { Action = "wait" };
            }
            ComputerDesktopResult result = await _backend.ExecuteAsync(request, cancellationToken);
            if (request.Action == "tree" && request.SessionId is not null &&
                result.Elements is { Count: > 0 } && result.WindowInputSupported)
                _background = ComputerBackgroundTarget.Create(request.SessionId, result, DateTimeOffset.UtcNow);
            return result;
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
