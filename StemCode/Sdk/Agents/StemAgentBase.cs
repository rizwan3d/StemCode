namespace StemCode.Sdk;

/// <summary>
/// Base class for custom agents. It validates input, supplies a temporary
/// session when the caller passes none, and serializes runs per session.
/// Implement <see cref="CreateSessionAsync"/> and <see cref="RunCoreAsync"/>.
/// </summary>
public abstract class StemAgentBase : IStemAgent
{
    protected StemAgentBase(string? name = null, string? id = null, string? description = null)
    {
        Id = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();
        Name = string.IsNullOrWhiteSpace(name) ? GetType().Name : name.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }

    public string Id { get; }

    public string Name { get; }

    public string? Description { get; }

    public abstract ValueTask<StemSession> CreateSessionAsync(CancellationToken cancellationToken = default);

    public async Task<StemResponse> RunAsync(
        StemRequest request,
        StemSession? session = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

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
