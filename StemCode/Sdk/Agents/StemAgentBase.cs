namespace StemCode.Sdk;

/// <summary>
/// Base class for custom agents. It validates input, supplies a temporary
/// session when the caller passes none, and serializes runs per session.
/// Implement <see cref="CreateSessionAsync"/> and <see cref="RunCoreAsync"/>.
/// </summary>
public abstract class StemAgentBase : IStemAgent
{
    private readonly StemAgentMiddlewarePipeline? _pipeline;

    protected StemAgentBase(string? name = null, string? id = null, string? description = null)
        : this(name, id, description, pipeline: null)
    {
    }

    private protected StemAgentBase(
        string? name,
        string? id,
        string? description,
        StemAgentMiddlewarePipeline? pipeline)
    {
        _pipeline = pipeline is { IsEmpty: false } ? pipeline : null;
        Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();
        Name = string.IsNullOrWhiteSpace(name) ? GetType().Name : name.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }

    public string Id { get; }

    public string Name { get; }

    public string? Description { get; }

    public abstract ValueTask<StemSession> CreateSessionAsync(CancellationToken cancellationToken = default);

    public Task<StemResponse> RunAsync(
        StemRequest request,
        StemSession? session = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return _pipeline is null
            ? RunDirectAsync(request, session, cancellationToken)
            : _pipeline.ExecuteAsync(
                new StemAgentRunContext(this, request, session, cancellationToken),
                context => RunDirectAsync(context.Request, context.Session, context.CancellationToken));
    }

    private async Task<StemResponse> RunDirectAsync(
        StemRequest request,
        StemSession? session,
        CancellationToken cancellationToken)
    {
        if (session is not null)
        {
            EnsureOwned(session);
            using IDisposable lease = await session.AcquireRunAsync(cancellationToken).ConfigureAwait(false);
            return await RunWithSessionAsync(request, session, cancellationToken).ConfigureAwait(false);
        }

        await using StemSession temporary = await CreateSessionAsync(cancellationToken).ConfigureAwait(false);
        using IDisposable temporaryLease = await temporary.AcquireRunAsync(cancellationToken).ConfigureAwait(false);
        return await RunWithSessionAsync(request, temporary, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<string> SerializeSessionAsync(
        StemSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        EnsureOwned(session);

        using IDisposable lease = await session.AcquireRunAsync(cancellationToken).ConfigureAwait(false);
        string? state = await SerializeSessionStateAsync(session, cancellationToken).ConfigureAwait(false);
        return StemSessionEnvelope.Serialize(new StemSessionEnvelope(
            StemSessionEnvelope.CurrentVersion,
            GetType().FullName ?? GetType().Name,
            Name,
            session.Id,
            new Dictionary<string, string>(session.Metadata, StringComparer.Ordinal),
            state));
    }

    public async ValueTask<StemSession> DeserializeSessionAsync(
        string serializedSession,
        CancellationToken cancellationToken = default)
    {
        StemSessionEnvelope envelope = StemSessionEnvelope.Deserialize(serializedSession);
        string agentType = GetType().FullName ?? GetType().Name;
        if (!string.Equals(envelope.AgentType, agentType, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The session was serialized by '{envelope.AgentType}', not '{agentType}'.",
                nameof(serializedSession));
        }

        return await RestoreAsync(envelope.SessionId, envelope, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<StemSession> CloneSessionAsync(
        StemSession session,
        CancellationToken cancellationToken = default)
    {
        string serialized = await SerializeSessionAsync(session, cancellationToken).ConfigureAwait(false);
        StemSessionEnvelope envelope = StemSessionEnvelope.Deserialize(serialized);
        return await RestoreAsync(Guid.NewGuid().ToString("D"), envelope, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the agent-specific state of a session, or null when the session
    /// has none. The session is exclusively held while this runs.
    /// </summary>
    protected virtual ValueTask<string?> SerializeSessionStateAsync(
        StemSession session,
        CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<string?>(null);
    }

    /// <summary>
    /// Recreates a session from state returned by <see cref="SerializeSessionStateAsync"/>.
    /// Override to support <see cref="DeserializeSessionAsync"/> and <see cref="CloneSessionAsync"/>.
    /// </summary>
    protected virtual ValueTask<StemSession> RestoreSessionAsync(
        string sessionId,
        string? state,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException(
            $"{GetType().Name} does not support restoring sessions. Override {nameof(RestoreSessionAsync)}.");
    }

    private async ValueTask<StemSession> RestoreAsync(
        string sessionId,
        StemSessionEnvelope envelope,
        CancellationToken cancellationToken)
    {
        StemSession session = await RestoreSessionAsync(sessionId, envelope.State, cancellationToken)
            .ConfigureAwait(false);
        EnsureOwned(session);
        foreach ((string key, string value) in envelope.Metadata)
        {
            session.Metadata[key] = value;
        }

        return session;
    }

    /// <summary>Runs one request on a session this agent owns. The session is exclusively held.</summary>
    protected abstract Task<StemResponse> RunCoreAsync(
        StemRequest request,
        StemSession session,
        CancellationToken cancellationToken);

    private async Task<StemResponse> RunWithSessionAsync(
        StemRequest request,
        StemSession session,
        CancellationToken cancellationToken)
    {
        StemResponse response = await RunCoreAsync(request, session, cancellationToken).ConfigureAwait(false);
        return response with
        {
            AgentId = response.AgentId ?? Id,
            SessionId = response.SessionId ?? session.Id
        };
    }

    private void EnsureOwned(StemSession session)
    {
        if (!string.Equals(session.AgentId, Id, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Session '{session.Id}' belongs to agent '{session.AgentId}', not '{Id}'.",
                nameof(session));
        }
    }
}
