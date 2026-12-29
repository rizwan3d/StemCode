namespace StemCode.Sdk;

/// <summary>
/// Polymorphic contract for anything that can answer a <see cref="StemRequest"/>.
/// The built-in <see cref="StemCodeAgent"/> implements it, and so can your own
/// agents (derive from <see cref="StemAgentBase"/> for the plumbing), which lets
/// orchestration code, middleware, and workflows treat every agent the same way.
/// </summary>
public interface IStemAgent
{
    /// <summary>Stable identifier for this agent instance.</summary>
    string Id { get; }

    /// <summary>Human-readable agent name.</summary>
    string Name { get; }

    /// <summary>Optional description of what the agent does.</summary>
    string? Description { get; }

    /// <summary>
    /// Creates a new, independent conversation for this agent. Sessions never
    /// share state with one another.
    /// </summary>
    ValueTask<StemSession> CreateSessionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs one request. When <paramref name="session"/> is null the run uses a
    /// fresh session that is disposed afterwards; pass a session to continue a
    /// conversation across runs.
    /// </summary>
    Task<StemResponse> RunAsync(
        StemRequest request,
        StemSession? session = null,
        CancellationToken cancellationToken = default);
}
