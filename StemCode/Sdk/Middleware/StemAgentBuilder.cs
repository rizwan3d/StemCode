namespace StemCode.Sdk;

/// <summary>
/// Base class for agents that wrap another agent. Every member forwards to
/// <see cref="InnerAgent"/>; override what you want to change. The wrapper
/// shares the inner agent's id, so sessions created by either work with both.
/// </summary>
public abstract class DelegatingStemAgent : IStemAgent
{
    protected DelegatingStemAgent(IStemAgent innerAgent)
    {
        InnerAgent = innerAgent ?? throw new ArgumentNullException(nameof(innerAgent));
    }

    protected IStemAgent InnerAgent { get; }

    public virtual string Id => InnerAgent.Id;

    public virtual string Name => InnerAgent.Name;

    public virtual string? Description => InnerAgent.Description;

    public virtual ValueTask<StemSession> CreateSessionAsync(CancellationToken cancellationToken = default) =>
        InnerAgent.CreateSessionAsync(cancellationToken);

    public virtual Task<StemResponse> RunAsync(
        StemRequest request,
        StemSession? session = null,
        CancellationToken cancellationToken = default) =>
        InnerAgent.RunAsync(request, session, cancellationToken);

    public virtual ValueTask<string> SerializeSessionAsync(StemSession session, CancellationToken cancellationToken = default) =>
        InnerAgent.SerializeSessionAsync(session, cancellationToken);

    public virtual ValueTask<StemSession> DeserializeSessionAsync(string serializedSession, CancellationToken cancellationToken = default) =>
        InnerAgent.DeserializeSessionAsync(serializedSession, cancellationToken);

    public virtual ValueTask<StemSession> CloneSessionAsync(StemSession session, CancellationToken cancellationToken = default) =>
        InnerAgent.CloneSessionAsync(session, cancellationToken);
}

/// <summary>Adds agent and response middleware around any <see cref="IStemAgent"/>.</summary>
public sealed class StemAgentBuilder
{
    private readonly IStemAgent _innerAgent;
    private readonly List<StemAgentMiddleware> _agentMiddleware = [];
    private readonly List<StemResponseMiddleware> _responseMiddleware = [];

    public StemAgentBuilder(IStemAgent innerAgent)
    {
        _innerAgent = innerAgent ?? throw new ArgumentNullException(nameof(innerAgent));
    }

    /// <summary>Adds middleware around each run. The first one added runs outermost.</summary>
    public StemAgentBuilder UseAgentMiddleware(StemAgentMiddleware middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _agentMiddleware.Add(middleware);
        return this;
    }

    /// <summary>Adds a transform applied to each final response, in the order added.</summary>
    public StemAgentBuilder UseResponseMiddleware(StemResponseMiddleware middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _responseMiddleware.Add(middleware);
        return this;
    }

    public IStemAgent Build()
    {
        StemAgentMiddlewarePipeline pipeline = new(_agentMiddleware, _responseMiddleware);
        return pipeline.IsEmpty ? _innerAgent : new MiddlewareStemAgent(_innerAgent, pipeline);
    }

    private sealed class MiddlewareStemAgent(IStemAgent innerAgent, StemAgentMiddlewarePipeline pipeline)
        : DelegatingStemAgent(innerAgent)
    {
        public override Task<StemResponse> RunAsync(
            StemRequest request,
            StemSession? session = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            return pipeline.ExecuteAsync(
                new StemAgentRunContext(this, request, session, cancellationToken),
                context => InnerAgent.RunAsync(context.Request, context.Session, context.CancellationToken));
        }
    }
}

public static partial class StemAgentExtensions
{
    /// <summary>Starts a builder that layers middleware around this agent.</summary>
    public static StemAgentBuilder AsBuilder(this IStemAgent agent) => new(agent);
}
