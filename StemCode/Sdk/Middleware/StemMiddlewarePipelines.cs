using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Sdk;

/// <summary>Runs agent middleware around a run, then response middleware on its result.</summary>
internal sealed class StemAgentMiddlewarePipeline
{
    private readonly StemAgentMiddleware[] _agentMiddleware;
    private readonly StemResponseMiddleware[] _responseMiddleware;

    public StemAgentMiddlewarePipeline(
        IEnumerable<StemAgentMiddleware> agentMiddleware,
        IEnumerable<StemResponseMiddleware> responseMiddleware)
    {
        _agentMiddleware = agentMiddleware.ToArray();
        _responseMiddleware = responseMiddleware.ToArray();
    }

    public bool IsEmpty => _agentMiddleware.Length == 0 && _responseMiddleware.Length == 0;

    public async Task<StemResponse> ExecuteAsync(StemAgentRunContext context, StemAgentRunDelegate terminal)
    {
        StemAgentRunDelegate next = terminal;
        for (int index = _agentMiddleware.Length - 1; index >= 0; index--)
        {
            StemAgentMiddleware middleware = _agentMiddleware[index];
            StemAgentRunDelegate inner = next;
            next = runContext => middleware(runContext, inner);
        }

        StemResponse response = await next(context).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Agent middleware returned a null response.");
        foreach (StemResponseMiddleware middleware in _responseMiddleware)
        {
            response = await middleware(context, response).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Response middleware returned a null response.");
        }

        return response;
    }
}

internal sealed class MiddlewareConversationProviderClient : IConversationProviderClient
{
    private readonly IConversationProviderClient _inner;
    private readonly IConversationResponseMapper _responseMapper;
    private readonly StemModelMiddleware[] _middleware;

    public MiddlewareConversationProviderClient(
        IConversationProviderClient inner,
        IConversationResponseMapper responseMapper,
        IReadOnlyList<StemModelMiddleware> middleware)
    {
        _inner = inner;
        _responseMapper = responseMapper;
        _middleware = middleware.ToArray();
    }

    public async Task<ConversationProviderPayload> SendAsync(
        ConversationProviderRequest request,
        CancellationToken cancellationToken)
    {
        StemModelCallDelegate next = context => _inner.SendAsync(context.Request, context.CancellationToken);
        for (int index = _middleware.Length - 1; index >= 0; index--)
        {
            StemModelMiddleware middleware = _middleware[index];
            StemModelCallDelegate inner = next;
            next = context => middleware(context, inner);
        }

        return await next(new StemModelCallContext(request, _responseMapper, cancellationToken)).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Model middleware returned a null payload.");
    }
}

internal sealed class MiddlewareToolInvoker : IToolInvoker
{
    private readonly IToolInvoker _inner;
    private readonly StemToolMiddleware[] _middleware;

    public MiddlewareToolInvoker(IToolInvoker inner, IReadOnlyList<StemToolMiddleware> middleware)
    {
        _inner = inner;
        _middleware = middleware.ToArray();
    }

    public async Task<ToolInvocationResult> InvokeAsync(
        ConversationToolCall toolCall,
        ReplSessionContext session,
        ConversationExecutionPhase executionPhase,
        IReadOnlySet<string> allowedToolNames,
        CancellationToken cancellationToken)
    {
        StemToolCallDelegate next = context => _inner.InvokeAsync(
            context.ToolCall,
            session,
            context.ExecutionPhase,
            context.AllowedToolNames,
            context.CancellationToken);
        for (int index = _middleware.Length - 1; index >= 0; index--)
        {
            StemToolMiddleware middleware = _middleware[index];
            StemToolCallDelegate inner = next;
            next = context => middleware(context, inner);
        }

        StemToolCallContext context = new(
            toolCall,
            session.SessionId,
            executionPhase,
            allowedToolNames,
            cancellationToken);
        return await next(context).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Tool middleware returned a null result.");
    }
}

/// <summary>Wraps the last registration of a service with a decorator, keeping its lifetime.</summary>
internal static class ServiceDecoration
{
    public static void Decorate<TService>(
        IServiceCollection services,
        Func<IServiceProvider, TService, TService> decorate)
        where TService : class
    {
        ServiceDescriptor? descriptor = services.LastOrDefault(
            candidate => candidate.ServiceType == typeof(TService) && !candidate.IsKeyedService);
        if (descriptor is null)
        {
            throw new InvalidOperationException($"No {typeof(TService).Name} is registered to decorate.");
        }

        services.Remove(descriptor);
        services.Add(ServiceDescriptor.Describe(
            typeof(TService),
            serviceProvider => decorate(serviceProvider, CreateInner<TService>(serviceProvider, descriptor)),
            descriptor.Lifetime));
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2072",
        Justification = "Implementation types come from existing registrations, which already preserve their constructors.")]
    private static TService CreateInner<TService>(IServiceProvider serviceProvider, ServiceDescriptor descriptor)
        where TService : class
    {
        object instance = descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(serviceProvider)
            ?? ActivatorUtilities.CreateInstance(serviceProvider, descriptor.ImplementationType!);
        return (TService)instance;
    }
}
