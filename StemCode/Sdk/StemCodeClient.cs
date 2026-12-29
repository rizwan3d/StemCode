using StemCode.Application.Abstractions;
using StemCode.Application.Backend;
using StemCode.Application.Models;
using StemCode.Sdk.Events;
using StemCode.Sdk.Internal;

namespace StemCode.Sdk;

/// <summary>
/// Embeddable, headless entry point for driving a StemCode coding agent from
/// your own application (an app builder, a server, a bot, automation, …).
///
/// Create one with the fluent <see cref="CreateBuilder"/>, configure a provider
/// and model, call <see cref="InitializeAsync"/> once, then drive turns with
/// <see cref="RunTurnAsync(string, CancellationToken)"/>. Subscribe to the
/// progress events to surface assistant text, reasoning, tool activity, and
/// plans in your UI. The completed assistant answer is returned from each turn.
/// </summary>
/// <example>
/// <code>
/// await using StemCodeClient client = StemCodeClient.CreateBuilder()
///     .UseAnthropic(apiKey, "claude-opus-4-8")
///     .WithWorkspace("/path/to/repo")
///     .AutoApproveTools()
///     .Build();
///
/// client.AssistantMessageChunkReceived += (_, e) => Console.Write(e.Text);
/// client.ToolCallsStarted += (_, e) => Console.WriteLine($"Running {e.ToolCalls.Count} tool(s)...");
///
/// await client.InitializeAsync(cancellationToken);
/// ConversationTurnResult result = await client.RunTurnAsync("Build a TODO app", cancellationToken);
/// Console.WriteLine(result.ResponseText);
/// </code>
/// </example>
public sealed class StemCodeClient : IAsyncDisposable
{
    private readonly StemCodeBackend _backend;
    private readonly HeadlessUiBridge _uiBridge;
    private readonly string? _workspaceRoot;
    private bool _initialized;

    internal StemCodeClient(
        StemCodeBackend backend,
        IAgentInteractionHandler? interactionHandler,
        string? workspaceRoot = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _uiBridge = new HeadlessUiBridge(this, interactionHandler);
        _workspaceRoot = string.IsNullOrWhiteSpace(workspaceRoot) ? null : Path.GetFullPath(workspaceRoot.Trim());
    }

    /// <summary>
    /// Scopes the call to the configured workspace so host configuration, git
    /// probes, MCP servers, and exports resolve that workspace instead of the
    /// process current directory. Lets one process host clients for several
    /// workspaces at once. The scope flows into awaited work and is restored on exit.
    /// </summary>
    private IDisposable? EnterWorkspace() =>
        _workspaceRoot is not null && WorkspaceRootScope.Current is null
            ? WorkspaceRootScope.Enter(_workspaceRoot)
            : null;

    /// <summary>Raised when the agent emits intermediate reasoning text.</summary>
    public event EventHandler<AssistantReasoningEventArgs>? ReasoningReceived;

    /// <summary>Raised when the agent emits incremental assistant text.</summary>
    public event EventHandler<AssistantMessageChunkEventArgs>? AssistantMessageChunkReceived;

    /// <summary>Raised when the agent is about to execute a batch of tool calls.</summary>
    public event EventHandler<ToolCallsEventArgs>? ToolCallsStarted;

    /// <summary>Raised when a batch of tool calls completes.</summary>
    public event EventHandler<ToolResultsEventArgs>? ToolResultsReceived;

    /// <summary>Raised when the execution plan changes during planning mode.</summary>
    public event EventHandler<ExecutionPlanEventArgs>? ExecutionPlanUpdated;

    /// <summary>Raised when a provider request is retried.</summary>
    public event EventHandler<ProviderRetryEventArgs>? ProviderRetry;

    /// <summary>Raised when the agent surfaces an informational, success, or error message.</summary>
    public event EventHandler<StatusMessageEventArgs>? StatusMessage;

    /// <summary>Creates a new fluent builder for configuring a <see cref="StemCodeClient"/>.</summary>
    public static StemCodeClientBuilder CreateBuilder()
    {
        return new StemCodeClientBuilder();
    }

    /// <summary>
    /// Initializes the underlying agent host, resolves the configured provider and
    /// model, and creates (or resumes) the session. Must be called once before any
    /// turn. Safe to await again; subsequent calls return the existing session.
    /// </summary>
    public async Task<StemCodeSession> InitializeAsync(CancellationToken cancellationToken = default)
    {
        using IDisposable? workspace = EnterWorkspace();
        BackendSessionInfo info = await _backend.InitializeAsync(_uiBridge, cancellationToken)
            .ConfigureAwait(false);
        _initialized = true;
        return StemCodeSession.FromBackend(info);
    }

    /// <summary>Runs a single agent turn for the given prompt and returns the completed result.</summary>
    public Task<ConversationTurnResult> RunTurnAsync(
        string prompt,
        CancellationToken cancellationToken = default)
    {
        return RunTurnAsync(prompt, [], cancellationToken);
    }

    /// <summary>Runs a single agent turn with attachments (for example files or images).</summary>
    public Task<ConversationTurnResult> RunTurnAsync(
        string prompt,
        IReadOnlyList<ConversationAttachment> attachments,
        CancellationToken cancellationToken = default)
    {
        return RunTurnCoreAsync(prompt, attachments, cancellationToken);
    }

    /// <summary>
    /// Runs a slash command (for example <c>/model</c> or <c>/profile</c>) against
    /// the current session, mirroring the interactive REPL command surface.
    /// </summary>
    public async Task<BackendCommandResult> RunCommandAsync(
        string commandText,
        CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        ArgumentException.ThrowIfNullOrWhiteSpace(commandText);

        using IDisposable? workspace = EnterWorkspace();
        return await _backend.RunCommandAsync(commandText, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        using IDisposable? workspace = EnterWorkspace();
        await _backend.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Captures the live conversation as a portable section snapshot.</summary>
    internal ConversationSectionSnapshot CaptureSnapshot()
    {
        EnsureInitialized();
        return _backend.CreateSectionSnapshot();
    }

    /// <summary>Applies per-run model/reasoning overrides until the returned scope is disposed.</summary>
    internal IDisposable ApplyRunOverrides(string? modelId, string? reasoningEffort, string? thinkingMode)
    {
        EnsureInitialized();
        using IDisposable? workspace = EnterWorkspace();
        return _backend.ApplyRunOverrides(modelId, reasoningEffort, thinkingMode);
    }

    internal void RaiseReasoning(string reasoningText)
    {
        ReasoningReceived?.Invoke(this, new AssistantReasoningEventArgs(reasoningText));
    }

    internal void RaiseAssistantMessageChunk(string text)
    {
        AssistantMessageChunkReceived?.Invoke(this, new AssistantMessageChunkEventArgs(text));
    }

    internal void RaiseToolCalls(IReadOnlyList<ConversationToolCall> toolCalls)
    {
        ToolCallsStarted?.Invoke(this, new ToolCallsEventArgs(toolCalls));
    }

    internal void RaiseToolResults(ToolExecutionBatchResult results)
    {
        ToolResultsReceived?.Invoke(this, new ToolResultsEventArgs(results));
    }

    internal void RaiseExecutionPlan(ExecutionPlanProgress progress)
    {
        ExecutionPlanUpdated?.Invoke(this, new ExecutionPlanEventArgs(progress));
    }

    internal void RaiseProviderRetry(ProviderRetryProgress progress)
    {
        ProviderRetry?.Invoke(this, new ProviderRetryEventArgs(progress));
    }

    internal void RaiseStatus(StatusMessageSeverity severity, string message)
    {
        StatusMessage?.Invoke(this, new StatusMessageEventArgs(severity, message));
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
        {
            throw new InvalidOperationException(
                "The StemCode client has not been initialized. Call InitializeAsync(...) first.");
        }
    }

    private async Task<ConversationTurnResult> RunTurnCoreAsync(
        string prompt,
        IReadOnlyList<ConversationAttachment> attachments,
        CancellationToken cancellationToken)
    {
        EnsureInitialized();
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentNullException.ThrowIfNull(attachments);

        using IDisposable? workspace = EnterWorkspace();
        _uiBridge.ResetAssistantMessageChunkTracking();
        ConversationTurnResult result = await _backend.RunTurnAsync(
            prompt,
            attachments,
            _uiBridge,
            cancellationToken).ConfigureAwait(false);

        if (!_uiBridge.HasObservedAssistantMessageChunks() &&
            !string.IsNullOrWhiteSpace(result.ResponseText))
        {
            RaiseAssistantMessageChunk(result.ResponseText);
        }

        return result;
    }
}
