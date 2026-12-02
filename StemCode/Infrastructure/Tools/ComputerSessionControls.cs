using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

// A process-held, per-user file lease survives between tool calls and is released on process exit.
internal sealed class ComputerSessionControls(IUserDataPathProvider paths) : IComputerSessionControls, IDisposable
{
    private readonly object _gate = new();
    private FileStream? _reservation;
    private string? _owner;
    private bool _active;

    private string LeasePath()
    {
        string directory = Path.GetDirectoryName(paths.GetConfigurationFilePath())!;
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "computer-action.lock");
    }

    public string Status(string sessionId)
    {
        lock (_gate)
            return _reservation is null ? "No reservation in this process." :
                _owner == sessionId ? "Reserved by this session." : "Reserved by another session in this process.";
    }

    public void Reserve(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            if (_active) throw new InvalidOperationException("A computer action is running.");
            if (_reservation is not null)
            {
                if (_owner != sessionId) throw new InvalidOperationException("Another session holds the desktop reservation.");
                return;
            }
            _reservation = ComputerDesktopService.AcquireLease(LeasePath());
            _owner = sessionId;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            if (_active) throw new InvalidOperationException("A computer action is running.");
            _reservation?.Dispose();
            _reservation = null;
            _owner = null;
        }
    }

    public IDisposable BeginAction(string? sessionId)
    {
        lock (_gate)
        {
            if (_active || (_reservation is not null && _owner != sessionId))
                throw new InvalidOperationException("Another session is using or has reserved the desktop.");
            FileStream? temporary = _reservation is null ? ComputerDesktopService.AcquireLease(LeasePath()) : null;
            _active = true;
            return new ActionLease(() =>
            {
                lock (_gate)
                {
                    try { temporary?.Dispose(); }
                    finally { _active = false; }
                }
            });
        }
    }

    public void Dispose() => Release();

    private sealed class ActionLease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
