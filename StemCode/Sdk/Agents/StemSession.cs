namespace StemCode.Sdk;

/// <summary>
/// One independent conversation with an <see cref="IStemAgent"/>. Sessions are
/// created by an agent, never share state with each other, and serialize their
/// own runs: two runs on the same session execute one after the other, while
/// runs on different sessions execute concurrently. Custom agents derive from
/// this type to hold their own conversation state.
/// </summary>
public abstract class StemSession : IAsyncDisposable
{
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly Dictionary<string, string> _metadata = new(StringComparer.Ordinal);
    private int _disposed;

    protected StemSession(string id, string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        Id = id;
        AgentId = agentId;
    }

    /// <summary>Session identifier.</summary>
    public string Id { get; protected set; }

    /// <summary>Id of the agent that owns this session.</summary>
    public string AgentId { get; }

    /// <summary>Caller-defined string metadata that travels with the session.</summary>
    public IDictionary<string, string> Metadata => _metadata;

    /// <summary>True once the session has been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Waits for exclusive use of this session for one run.</summary>
    internal async ValueTask<IDisposable> AcquireRunAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new RunLease(_runGate);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await DisposeCoreAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases resources held by a derived session.</summary>
    protected virtual ValueTask DisposeCoreAsync() => ValueTask.CompletedTask;

    private sealed class RunLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
