using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Sdk;

/// <summary>State for one agent run as it flows through agent middleware.</summary>
public sealed class StemAgentRunContext
{
    internal StemAgentRunContext(
        IStemAgent agent,
        StemRequest request,
        StemSession? session,
        CancellationToken cancellationToken)
    {
        Agent = agent;
        Request = request;
        Session = session;
        CancellationToken = cancellationToken;
    }

    /// <summary>The agent being run.</summary>
    public IStemAgent Agent { get; }

    /// <summary>The request. Middleware may replace it before calling the next step.</summary>
    public StemRequest Request
    {
        get;
        set => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>The session, or null when the run will use a temporary session.</summary>
    public StemSession? Session { get; set; }

    public CancellationToken CancellationToken { get; }

    /// <summary>Values shared between middleware for this run.</summary>
    public IDictionary<string, object?> Items { get; } = new Dictionary<string, object?>(StringComparer.Ordinal);
}

/// <summary>The next step of an agent run.</summary>
public delegate Task<StemResponse> StemAgentRunDelegate(StemAgentRunContext context);

/// <summary>Wraps a whole agent run: inspect or replace the request, short-circuit, retry, or post-process.</summary>
public delegate Task<StemResponse> StemAgentMiddleware(StemAgentRunContext context, StemAgentRunDelegate next);

/// <summary>Transforms the final response of an agent run.</summary>
public delegate ValueTask<StemResponse> StemResponseMiddleware(StemAgentRunContext context, StemResponse response);

/// <summary>State for one model call as it flows through model middleware.</summary>
public sealed class StemModelCallContext
{
    private readonly IConversationResponseMapper _responseMapper;

    internal StemModelCallContext(
        ConversationProviderRequest request,
        IConversationResponseMapper responseMapper,
        CancellationToken cancellationToken)
    {
        Request = request;
        _responseMapper = responseMapper;
        CancellationToken = cancellationToken;
    }

    /// <summary>The provider request. Middleware may replace it before calling the next step.</summary>
    public ConversationProviderRequest Request
    {
        get;
        set => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    public CancellationToken CancellationToken { get; }

    /// <summary>Parses a raw provider payload into assistant text, tool calls, and usage.</summary>
    public ConversationResponse ParseResponse(ConversationProviderPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return _responseMapper.Map(payload);
    }
}

/// <summary>The next step of a model call.</summary>
public delegate Task<ConversationProviderPayload> StemModelCallDelegate(StemModelCallContext context);

/// <summary>Wraps every model call: inspect or rewrite the request, cache, retry, or replace the payload.</summary>
public delegate Task<ConversationProviderPayload> StemModelMiddleware(StemModelCallContext context, StemModelCallDelegate next);

/// <summary>State for one tool call as it flows through tool middleware.</summary>
public sealed class StemToolCallContext
{
    internal StemToolCallContext(
        ConversationToolCall toolCall,
        string sessionId,
        ConversationExecutionPhase executionPhase,
        IReadOnlySet<string> allowedToolNames,
        CancellationToken cancellationToken)
    {
        ToolCall = toolCall;
        SessionId = sessionId;
        ExecutionPhase = executionPhase;
        AllowedToolNames = allowedToolNames;
        CancellationToken = cancellationToken;
    }

    /// <summary>The tool call. Middleware may replace it (for example to rewrite arguments).</summary>
    public ConversationToolCall ToolCall
    {
        get;
        set => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Id of the conversation session the call belongs to.</summary>
    public string SessionId { get; }

    public ConversationExecutionPhase ExecutionPhase { get; }

    /// <summary>Tools the active profile allows in this phase.</summary>
    public IReadOnlySet<string> AllowedToolNames { get; }

    public CancellationToken CancellationToken { get; }

    /// <summary>Creates a permission-denied result to return instead of running the tool.</summary>
    public ToolInvocationResult Deny(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        string json = System.Text.Json.JsonSerializer.Serialize(
            reason,
            StemMiddlewareJsonContext.Default.String);
        return new ToolInvocationResult(
            ToolCall.Id,
            ToolCall.Name,
            ToolResult.PermissionDenied(reason, "{\"error\":" + json + "}"));
    }
}

/// <summary>The next step of a tool call.</summary>
public delegate Task<ToolInvocationResult> StemToolCallDelegate(StemToolCallContext context);

/// <summary>Wraps every tool call: audit, deny, rewrite arguments, or replace the result.</summary>
public delegate Task<ToolInvocationResult> StemToolMiddleware(StemToolCallContext context, StemToolCallDelegate next);

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class StemMiddlewareJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
