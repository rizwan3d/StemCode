using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using StemCode.Application.Backend;
using StemCode.Application.Models;
using StemCode.Sdk;

namespace StemCode.Web;

/// <summary>
/// Runs StemCode agent turns on the server. Each conversation has its own lane, so
/// its prompts run in order while different conversations run in parallel up to a
/// configurable limit. A task waiting for browser input gives up its slot, so it
/// cannot hold back other conversations. Live agent runtimes are kept between turns
/// and disposed after they have been idle for a while; the next prompt resumes the
/// persisted StemCode session.
/// </summary>
public sealed class AgentJobService : BackgroundService
{
    public const int MaxAttachments = 10;
    public const long MaxAttachmentBytes = 20 * 1024 * 1024;
    private const int MaxPendingJobsPerConversation = 5;
    private static readonly JsonSerializerOptions MetricsJson = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan EventDrainTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<Guid, Lane> _lanes = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<WebStreamNotification>>> _subscribers = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _slots;
    private readonly TimeSpan _runtimeIdleLifetime;
    private long _configGeneration;
    private readonly WebStateStore _store;
    private readonly WorkspaceBrowser? _workspaces;
    private readonly ILogger<AgentJobService> _logger;

    public AgentJobService(WebStateStore store, ILogger<AgentJobService> logger, IConfiguration? configuration = null, WorkspaceBrowser? workspaces = null)
    {
        _store = store;
        _logger = logger;
        _workspaces = workspaces;
        int maxConcurrent = ReadInt(configuration, "STEMCODE_WEB_MAX_CONCURRENT_TASKS", "StemCodeWeb:MaxConcurrentTasks", Math.Max(4, Environment.ProcessorCount), 1, 256);
        int idleMinutes = ReadInt(configuration, "STEMCODE_WEB_RUNTIME_IDLE_MINUTES", "StemCodeWeb:RuntimeIdleMinutes", 30, 1, 24 * 60);
        _slots = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _runtimeIdleLifetime = TimeSpan.FromMinutes(idleMinutes);
    }

    // ---- Public API --------------------------------------------------------

    public async Task EnqueuePromptAsync(Guid conversationId, string prompt, IReadOnlyList<WebAttachmentRequest>? attachments = null)
    {
        IReadOnlyList<ConversationAttachment> normalizedAttachments = NormalizeAttachments(attachments);
        EnsureNotBusy(conversationId);
        string? attachmentData = normalizedAttachments.Count == 0
            ? null
            : JsonSerializer.Serialize(normalizedAttachments.Select(item => new { name = item.Name, mediaType = item.MediaType }), MetricsJson);
        await _store.AppendEventAsync(conversationId, "message", "user", prompt, data: attachmentData);
        await _store.SetStatusAsync(conversationId, "queued");
        Enqueue(new AgentJob(conversationId, prompt, false, normalizedAttachments));
        Notify(conversationId);
    }

    public async Task EnqueueCommandAsync(Guid conversationId, string command)
    {
        if (WebCommandPolicy.Reject(command) is { } reason) throw new ArgumentException(reason);
        EnsureNotBusy(conversationId);
        string? workspace = (await _store.GetConversationAsync(conversationId))?.Workspace;
        bool runsAsPrompt = WebCommandPolicy.RunsAsPrompt(command, workspace);
        await _store.AppendEventAsync(conversationId, "message", "user", command, name: "command");
        await _store.SetStatusAsync(conversationId, "queued");
        Enqueue(new AgentJob(conversationId, command, !runsAsPrompt, []));
        Notify(conversationId);
    }

    public async Task<bool> ResolveInteractionAsync(Guid conversationId, ResolveInteractionRequest request)
    {
        if (!_lanes.TryGetValue(conversationId, out Lane? lane) || lane.Interactions is not { } interactions) return false;
        bool resolved = interactions.Resolve(request);
        if (resolved)
        {
            await _store.SetStatusAsync(conversationId, "running");
            Notify(conversationId);
        }
        return resolved;
    }

    /// <summary>
    /// Sends the most recent prompt again. Attachments are not stored with the
    /// transcript, so only the prompt text is resent.
    /// </summary>
    public async Task<bool> RetryAsync(Guid conversationId)
    {
        string? prompt = await _store.GetLastUserPromptAsync(conversationId);
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        await EnqueuePromptAsync(conversationId, prompt);
        return true;
    }

    /// <summary>
    /// Makes every conversation build a fresh agent runtime on its next turn (resuming
    /// its session), so changes to StemCode's agent-profile.json, such as MCP servers,
    /// take effect without restarting the server.
    /// </summary>
    public void ReloadRuntimes() => Interlocked.Increment(ref _configGeneration);

    public bool IsActive(Guid conversationId) =>
        _lanes.TryGetValue(conversationId, out Lane? lane) && lane.IsBusy;

    /// <summary>Stops the running job and discards prompts queued behind it.</summary>
    public async Task<bool> StopConversationAsync(Guid conversationId)
    {
        if (!_lanes.TryGetValue(conversationId, out Lane? lane)) return false;
        CancellationTokenSource? current;
        int discarded;
        lock (lane.Sync)
        {
            discarded = lane.Pending.Count;
            lane.Pending.Clear();
            current = lane.Current;
        }

        if (current is not null)
        {
            try { current.Cancel(); }
            catch (ObjectDisposedException) { }
            return true;
        }

        if (discarded == 0) return false;
        await SafeAsync(conversationId, async () =>
        {
            await _store.AppendEventAsync(conversationId, "status", null, "Execution stopped.", status: "cancelled");
            await _store.SetStatusAsync(conversationId, "cancelled");
        });
        Notify(conversationId);
        return true;
    }

    /// <summary>
    /// Identifies the settings a live agent runtime was built with. Only values that
    /// change how the client is constructed belong here: timestamps do not (model
    /// discovery touches them on every session start), and custom instructions are
    /// delivered per turn, so changing them must not discard the session.
    /// </summary>
    public static string RuntimeFingerprint(WebSettings settings, string apiKey, string workspace) =>
        JsonSerializer.Serialize(new
        {
            settings.Provider, settings.Model, settings.BaseUrl, settings.Profile, settings.ThinkingMode,
            settings.ReasoningEffort, settings.AutoApproveTools, settings.ProductTelemetry, settings.ShowReasoning,
            settings.OpenAiTransport,
            ApiKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(apiKey))),
            Workspace = workspace
        });

    /// <summary>Pushes a fresh snapshot to open browser streams after an out-of-band change.</summary>
    public void NotifyChanged(Guid conversationId) => Notify(conversationId);

    public static string ComposeInstructions(string? global, string? conversation) =>
        string.Join(Environment.NewLine + Environment.NewLine, new[] { global, conversation }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim()));

    /// <summary>
    /// The SDK has no hook that appends to StemCode's base system prompt, so user
    /// instructions travel with the prompt. They are sent on the first turn of a
    /// runtime and again only when they change, to avoid repeating them every turn.
    /// </summary>
    public static string ApplyInstructions(string prompt, string instructions, string? previouslySent)
    {
        if (string.Equals(instructions, previouslySent ?? string.Empty, StringComparison.Ordinal)) return prompt;
        if (instructions.Length == 0)
            return previouslySent is null
                ? prompt
                : $"""
                  <user-instructions>
                  The user removed their earlier custom instructions; they no longer apply.
                  </user-instructions>

                  {prompt}
                  """;
        return $"""
               <user-instructions>
               The user configured these standing instructions. Follow them unless they conflict with system or safety rules.

               {instructions}
               </user-instructions>

               {prompt}
               """;
    }

    public WebNotificationSubscription Subscribe(Guid conversationId)
    {
        Guid subscriptionId = Guid.NewGuid();
        Channel<WebStreamNotification> channel = Channel.CreateBounded<WebStreamNotification>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false
        });
        ConcurrentDictionary<Guid, Channel<WebStreamNotification>> subscribers =
            _subscribers.GetOrAdd(conversationId, _ => new());
        subscribers[subscriptionId] = channel;
        return new WebNotificationSubscription(channel.Reader, () => RemoveSubscriber(conversationId, subscriptionId));
    }

    /// <summary>Stops a conversation's work and releases its runtime before it is deleted.</summary>
    public async Task ForgetAsync(Guid conversationId)
    {
        if (_lanes.TryRemove(conversationId, out Lane? lane))
        {
            CancellationTokenSource? current;
            lock (lane.Sync)
            {
                lane.Removed = true;
                lane.Pending.Clear();
                current = lane.Current;
            }
            try { current?.Cancel(); }
            catch (ObjectDisposedException) { }

            try { await lane.PumpTask.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException) { _logger.LogWarning("Conversation {ConversationId} did not stop within 15 seconds of being deleted.", conversationId); }

            if (await lane.RuntimeGate.WaitAsync(TimeSpan.FromSeconds(15)))
            {
                try
                {
                    RuntimeState? runtime = lane.Runtime;
                    lane.Runtime = null;
                    if (runtime is not null) await DisposeQuietlyAsync(runtime);
                }
                finally { lane.RuntimeGate.Release(); }
            }
        }

        if (_subscribers.TryRemove(conversationId, out ConcurrentDictionary<Guid, Channel<WebStreamNotification>>? subscribers))
            foreach (Channel<WebStreamNotification> channel in subscribers.Values) channel.Writer.TryComplete();
    }

    // ---- Hosting -----------------------------------------------------------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await EvictIdleRuntimesAsync(); }
                catch (Exception exception) { _logger.LogWarning(exception, "Releasing idle agent runtimes failed."); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _shutdown.Cancel();
        Task[] pumps = _lanes.Values.Select(lane => lane.PumpTask).ToArray();
        try { await Task.WhenAll(pumps).WaitAsync(cancellationToken); }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            _logger.LogWarning("Some StemCode tasks did not stop before the shutdown timeout.");
        }

        await base.StopAsync(cancellationToken);
        foreach (Lane lane in _lanes.Values)
        {
            RuntimeState? runtime = lane.Runtime;
            lane.Runtime = null;
            if (runtime is not null) await DisposeQuietlyAsync(runtime);
        }
    }

    public override void Dispose()
    {
        _shutdown.Dispose();
        _slots.Dispose();
        base.Dispose();
    }

    // ---- Lanes -------------------------------------------------------------

    private void EnsureNotBusy(Guid conversationId)
    {
        if (_lanes.TryGetValue(conversationId, out Lane? lane) && lane.IsBusy)
            throw new InvalidOperationException("StemCode is still working on this task. Wait for it to finish, or stop it first.");
    }

    private void Enqueue(AgentJob job)
    {
        if (_shutdown.IsCancellationRequested) throw new InvalidOperationException("The server is shutting down.");
        while (true)
        {
            Lane lane = _lanes.GetOrAdd(job.ConversationId, _ => new Lane());
            lock (lane.Sync)
            {
                if (lane.Removed) continue;
                if (lane.Pending.Count >= MaxPendingJobsPerConversation)
                    throw new InvalidOperationException("Too many prompts are queued for this task.");
                lane.Pending.Enqueue(job);
                lane.LastUsed = DateTimeOffset.UtcNow;
                if (!lane.Pumping)
                {
                    lane.Pumping = true;
                    lane.PumpTask = Task.Run(() => PumpAsync(job.ConversationId, lane));
                }
                return;
            }
        }
    }

    private async Task PumpAsync(Guid id, Lane lane)
    {
        while (true)
        {
            AgentJob job;
            lock (lane.Sync)
            {
                if (lane.Pending.Count == 0 || lane.Removed || _shutdown.IsCancellationRequested)
                {
                    lane.Pending.Clear();
                    lane.Pumping = false;
                    lane.LastUsed = DateTimeOffset.UtcNow;
                    return;
                }
                job = lane.Pending.Dequeue();
            }

            try { await RunGuardedAsync(id, lane, job); }
            catch (Exception exception)
            {
                // RunGuardedAsync handles its own failures; this only protects the pump.
                _logger.LogError(exception, "Unexpected failure while running a StemCode job for {ConversationId}.", id);
            }
        }
    }

    private async Task RunGuardedAsync(Guid id, Lane lane, AgentJob job)
    {
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        JobSlot slot = new(_slots);
        lock (lane.Sync)
        {
            lane.Current = cancellation;
            lane.Slot = slot;
        }

        bool runtimeHeld = false;
        try
        {
            await lane.RuntimeGate.WaitAsync(cancellation.Token);
            runtimeHeld = true;
            await slot.AcquireAsync(cancellation.Token);
            await RunJobAsync(id, lane, job, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await FinishAsync(id, lane, "cancelled", "cancelled",
                _shutdown.IsCancellationRequested ? "Execution stopped because the server is shutting down." : "Execution stopped.");
        }
        catch (OperationCanceledException)
        {
            await FinishAsync(id, lane, "cancelled", "cancelled", "Interaction cancelled.");
        }
        catch (Exception exception)
        {
            if (await _store.ExistsAsync(id))
            {
                _logger.LogError(exception, "StemCode web job {ConversationId} failed", id);
                await FinishAsync(id, lane, "failed", "error", Describe(exception));
            }
            else
            {
                _logger.LogDebug(exception, "Conversation {ConversationId} was deleted while its job ran.", id);
            }
        }
        finally
        {
            slot.Release();
            if (runtimeHeld) lane.RuntimeGate.Release();
            lock (lane.Sync)
            {
                lane.Current = null;
                lane.Slot = null;
                lane.LastUsed = DateTimeOffset.UtcNow;
            }
            Notify(id);
        }
    }

    /// <summary>Settles the transcript after a job stopped or failed.</summary>
    private async Task FinishAsync(Guid id, Lane lane, string conversationStatus, string eventStatus, string message)
    {
        if (lane.Runtime is { } runtime)
        {
            await DrainEventsAsync(runtime);
            await SafeAsync(id, () => CompleteAssistantSegmentAsync(id, runtime));
        }

        await SafeAsync(id, async () =>
        {
            await _store.SettleInFlightEventsAsync(id, eventStatus == "error" ? "error" : "cancelled");
            await _store.AppendEventAsync(id, "status", null, message, status: eventStatus);
            await _store.SetStatusAsync(id, conversationStatus);
        });
    }

    private async Task RunJobAsync(Guid id, Lane lane, AgentJob job, CancellationToken cancellationToken)
    {
        WebConversation conversation = await _store.GetConversationAsync(id)
            ?? throw new KeyNotFoundException("Conversation was deleted.");
        (WebSettings settings, string apiKey) = await _store.GetSettingsAsync();
        if (!settings.OnboardingComplete) throw new InvalidOperationException("Complete provider setup in Settings first.");
        EnsureWorkspaceAvailable(conversation.Workspace);

        await _store.SetStatusAsync(id, "running");
        Notify(id);

        RuntimeState runtime = await GetRuntimeAsync(id, lane, conversation, settings, apiKey, cancellationToken);
        await DrainEventsAsync(runtime);
        runtime.ActiveAssistantSequence = null;
        runtime.ActiveAssistantText = string.Empty;
        runtime.ToolSequences.Clear();

        if (job.IsCommand)
        {
            var result = await runtime.Client.RunCommandAsync(job.Content, cancellationToken);
            await DrainEventsAsync(runtime);
            await CompleteAssistantSegmentAsync(id, runtime);
            runtime.SessionId = result.SessionInfo.SessionId;
            await _store.UpdateAvailableModelsAsync(settings.Provider, result.SessionInfo.ModelId, result.SessionInfo.AvailableModelIds);
            string severity = result.CommandResult.FeedbackKind.ToString().ToLowerInvariant();
            await AddEventAsync(id, "message", "assistant", result.CommandResult.Message ?? "Command completed.",
                name: "command-result", status: severity is "error" ? "error" : "complete");
            await AddEventAsync(id, "status", null,
                $"{result.SessionInfo.ProviderName} · {result.SessionInfo.ModelId} · {result.SessionInfo.AgentProfileName}", name: "session");
        }
        else
        {
            string instructions = ComposeInstructions(settings.CustomInstructions, conversation.Instructions);
            // Slash prompts (custom commands, MCP prompts) and "!" shell lines are recognized
            // only at the start of the input, so instructions wait for the next plain prompt.
            bool directive = job.Content.TrimStart() is ['/' or '!', ..];
            string prompt = directive ? job.Content : ApplyInstructions(job.Content, instructions, runtime.SentInstructions);
            runtime.ObservedAssistantText = false;
            ConversationTurnResult result = await runtime.Client.RunTurnAsync(prompt, job.Attachments, cancellationToken);
            if (!directive) runtime.SentInstructions = instructions;
            await DrainEventsAsync(runtime);

            if (runtime.ActiveAssistantSequence is not null)
            {
                await CompleteAssistantSegmentAsync(id, runtime);
            }
            else if (!string.IsNullOrWhiteSpace(result.ResponseText) && !runtime.ObservedAssistantText)
            {
                await AddEventAsync(id, "message", "assistant", result.ResponseText);
            }
            if (result.Metrics is { } metrics)
            {
                await AddEventAsync(id, "metrics", null, JsonSerializer.Serialize(new
                {
                    elapsedMs = (long)metrics.Elapsed.TotalMilliseconds,
                    inputTokens = metrics.EstimatedInputTokens,
                    outputTokens = metrics.EstimatedOutputTokens,
                    cachedInputTokens = metrics.CachedInputTokens,
                    sessionOutputTokens = metrics.SessionEstimatedOutputTokens,
                    toolRounds = metrics.ToolRoundCount,
                    retries = metrics.ProviderRetryCount,
                    provider = metrics.ProviderName,
                    model = metrics.ModelId
                }, MetricsJson));
            }
        }

        await _store.SettleInFlightEventsAsync(id, "cancelled");
        await _store.SetStatusAsync(id, "idle", runtime.SessionId);
        Notify(id);
    }

    private void EnsureWorkspaceAvailable(string workspace)
    {
        if (!Directory.Exists(workspace))
            throw new InvalidOperationException($"The workspace '{workspace}' no longer exists on the server.");
        if (_workspaces is not null && !_workspaces.IsAllowed(workspace))
            throw new InvalidOperationException($"The workspace '{workspace}' is outside the server's configured workspace roots.");
    }

    // ---- Runtimes ----------------------------------------------------------

    private async Task<RuntimeState> GetRuntimeAsync(Guid id, Lane lane, WebConversation conversation, WebSettings settings, string apiKey, CancellationToken cancellationToken)
    {
        string fingerprint = RuntimeFingerprint(settings, apiKey, conversation.Workspace) + "#" + Interlocked.Read(ref _configGeneration);
        if (lane.Runtime is { } existing)
        {
            if (existing.Fingerprint == fingerprint) return existing;
            lane.Runtime = null;
            // Keep the conversation's StemCode session: a settings change starts a
            // new runtime that resumes the same session with the new settings.
            conversation.SessionId = existing.SessionId ?? conversation.SessionId;
            await DisposeQuietlyAsync(existing);
        }

        RuntimeState runtime;
        string? resume = conversation.SessionId;
        try
        {
            runtime = await CreateRuntimeAsync(id, lane, conversation.Workspace, resume, settings, apiKey, fingerprint, cancellationToken);
        }
        catch (Exception exception) when (resume is not null && exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Could not resume StemCode session {SessionId} for {ConversationId}; starting a new session.", resume, id);
            await _store.ClearSessionAsync(id);
            await AddEventAsync(id, "status", null,
                "The previous agent session could not be resumed, so a new one was started. Earlier messages stay visible here but are not in the agent's context.",
                "warning", status: "warning");
            runtime = await CreateRuntimeAsync(id, lane, conversation.Workspace, null, settings, apiKey, fingerprint, cancellationToken);
        }

        lane.Runtime = runtime;
        return runtime;
    }

    private async Task<RuntimeState> CreateRuntimeAsync(Guid id, Lane lane, string workspace, string? resumeSessionId, WebSettings settings, string apiKey, string fingerprint, CancellationToken cancellationToken)
    {
        WebInteractionHandler interactions = new(id, _store, () => Notify(id), () => lane.Slot, _logger, settings);
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .WithAppSurface(BackendRuntimeOptions.WebSurface)
            .UseProvider(WebProviders.CreateProfile(settings), apiKey, settings.Model)
            .WithWorkspace(workspace)
            .WithProfile(settings.Profile)
            .WithThinkingMode(settings.ThinkingMode)
            .WithReasoningEffort(settings.ReasoningEffort)
            .UseInteractionHandler(interactions)
            .UseStemCodeSystemPrompt();

        if (settings.AutoApproveTools) builder.AutoApproveTools();
        if (settings.ProductTelemetry) builder.EnableProductTelemetry();
        if (!string.IsNullOrWhiteSpace(resumeSessionId)) builder.ResumeSession(resumeSessionId);

        StemCodeClient client = builder.Build();
        RuntimeState runtime = new(client, fingerprint, interactions);
        WireEvents(id, runtime, settings.ShowReasoning);
        // Session start can already ask questions (for example during resume).
        lane.Interactions = interactions;
        StemCodeSession session;
        try
        {
            session = await client.InitializeAsync(cancellationToken);
        }
        catch
        {
            await DisposeQuietlyAsync(runtime);
            throw;
        }

        runtime.SessionId = session.SessionId;
        await _store.UpdateAvailableModelsAsync(settings.Provider, session.ModelId, session.AvailableModelIds);
        await AddEventAsync(id, "status", null, $"{session.ProviderName} · {session.ModelId} · {session.AgentProfileName}", name: "session");
        return runtime;
    }

    private async Task EvictIdleRuntimesAsync()
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - _runtimeIdleLifetime;
        foreach ((Guid id, Lane lane) in _lanes)
        {
            if (lane.IsBusy || lane.LastUsed > cutoff) continue;
            if (!await lane.RuntimeGate.WaitAsync(0)) continue;
            RuntimeState? runtime;
            try
            {
                lock (lane.Sync)
                {
                    if (lane.IsBusy || lane.LastUsed > cutoff) continue;
                    runtime = lane.Runtime;
                    lane.Runtime = null;
                    lane.Removed = true;
                    _lanes.TryRemove(new KeyValuePair<Guid, Lane>(id, lane));
                }
                if (runtime is not null)
                {
                    _logger.LogDebug("Releasing idle agent runtime for {ConversationId}.", id);
                    await DisposeQuietlyAsync(runtime);
                }
            }
            finally { lane.RuntimeGate.Release(); }
        }
    }

    private async Task DisposeQuietlyAsync(RuntimeState runtime)
    {
        runtime.Interactions.CancelAll();
        try { await runtime.Client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (Exception exception) { _logger.LogWarning(exception, "Disposing an agent runtime failed."); }
    }

    // ---- Agent events ------------------------------------------------------

    private void WireEvents(Guid id, RuntimeState runtime, bool showReasoning)
    {
        runtime.Client.AssistantMessageChunkReceived += (_, args) => QueueAssistantChunk(id, runtime, args.Text);
        runtime.Client.ReasoningReceived += (_, args) =>
        {
            if (showReasoning && !string.IsNullOrWhiteSpace(args.ReasoningText))
                QueueEvent(id, runtime, async () =>
                {
                    await CompleteAssistantSegmentAsync(id, runtime);
                    await AddEventAsync(id, "reasoning", "assistant", args.ReasoningText);
                });
        };
        runtime.Client.ToolCallsStarted += (_, args) =>
        {
            foreach (ConversationToolCall call in args.ToolCalls)
                QueueEvent(id, runtime, async () =>
                {
                    await CompleteAssistantSegmentAsync(id, runtime);
                    WebEvent item = await AddEventAsync(id, "tool", null, call.ArgumentsJson, call.Name, call.Id, "running");
                    runtime.ToolSequences[call.Id] = item.Sequence;
                });
        };
        runtime.Client.ToolResultsReceived += (_, args) =>
        {
            foreach (ToolInvocationResult result in args.Results.Results)
                QueueEvent(id, runtime, async () =>
                {
                    await CompleteAssistantSegmentAsync(id, runtime);
                    string status = result.Result.IsSuccess ? "complete" : "error";
                    string display = TruncateToolOutput(result.ToDisplayText());
                    if (runtime.ToolSequences.TryGetValue(result.ToolCallId, out long sequence))
                    {
                        await _store.UpdateEventAsync(id, sequence, item =>
                        {
                            item.Result = display;
                            item.Status = status;
                            return item;
                        });
                        Notify(id, sequence);
                    }
                    else
                    {
                        await AddEventAsync(id, "tool-result", null, display, result.ToolName, result.ToolCallId, status);
                    }
                });
        };
        runtime.Client.ExecutionPlanUpdated += (_, args) => QueueEvent(id, runtime, async () =>
        {
            await CompleteAssistantSegmentAsync(id, runtime);
            await AddEventAsync(id, "plan", null, JsonSerializer.Serialize(args.Progress, MetricsJson));
        });
        runtime.Client.ProviderRetry += (_, args) => QueueEvent(id, runtime, async () =>
        {
            await CompleteAssistantSegmentAsync(id, runtime);
            await AddEventAsync(id, "status", null, DescribeRetry(args.Progress), "retry", status: "warning");
        });
        runtime.Client.StatusMessage += (_, args) => QueueEvent(id, runtime, async () =>
        {
            if (string.IsNullOrWhiteSpace(args.Message)) return;
            await CompleteAssistantSegmentAsync(id, runtime);
            string severity = args.Severity.ToString().ToLowerInvariant();
            await AddEventAsync(id, "status", null, args.Message, severity, status: severity);
        });
    }

    private const int MaxToolOutputCharacters = 200_000;

    /// <summary>Keeps very large tool output from bloating the transcript and every browser snapshot.</summary>
    public static string TruncateToolOutput(string text) =>
        text.Length <= MaxToolOutputCharacters
            ? text
            : text[..MaxToolOutputCharacters] + $"\n\n… output truncated ({text.Length - MaxToolOutputCharacters:N0} more characters).";

    private static string DescribeRetry(ProviderRetryProgress progress) =>
        string.IsNullOrWhiteSpace(progress.Reason)
            ? $"Retrying the provider request (attempt {progress.Attempt} of {progress.MaxAttempts})."
            : $"Retrying the provider request (attempt {progress.Attempt} of {progress.MaxAttempts}): {progress.Reason}";

    private void QueueAssistantChunk(Guid id, RuntimeState runtime, string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        runtime.ObservedAssistantText = true;
        QueueEvent(id, runtime, async () =>
        {
            if (runtime.ActiveAssistantSequence is not long sequence)
            {
                WebEvent assistant = await AddEventAsync(id, "message", "assistant", string.Empty, status: "streaming");
                sequence = assistant.Sequence;
                runtime.ActiveAssistantSequence = sequence;
                runtime.ActiveAssistantText = string.Empty;
            }
            runtime.ActiveAssistantText += chunk;
            string text = runtime.ActiveAssistantText;
            await _store.UpdateEventAsync(id, sequence, item => { item.Content = text; return item; }, persist: false);
            Publish(id, new WebStreamNotification("assistant-delta", sequence, text));
        });
    }

    /// <summary>
    /// Chains event handling so the transcript keeps the agent's order. A failing
    /// step is logged and does not poison the chain for later events or turns.
    /// </summary>
    private void QueueEvent(Guid id, RuntimeState runtime, Func<Task> action)
    {
        lock (runtime.EventGate)
            runtime.PendingEvents = RunAfterAsync(runtime.PendingEvents, id, action);
    }

    private async Task RunAfterAsync(Task previous, Guid id, Func<Task> action)
    {
        try { await previous; }
        catch { /* already logged by the step that failed */ }
        await SafeAsync(id, action);
    }

    private async Task DrainEventsAsync(RuntimeState runtime)
    {
        Task pending;
        lock (runtime.EventGate) pending = runtime.PendingEvents;
        try { await pending.WaitAsync(EventDrainTimeout); }
        catch (TimeoutException) { _logger.LogWarning("Timed out waiting for agent events to be recorded."); }
        catch (Exception exception) { _logger.LogDebug(exception, "An agent event failed to record."); }
    }

    private async Task CompleteAssistantSegmentAsync(Guid id, RuntimeState runtime)
    {
        if (runtime.ActiveAssistantSequence is not long sequence) return;
        string text = runtime.ActiveAssistantText;
        runtime.ActiveAssistantSequence = null;
        runtime.ActiveAssistantText = string.Empty;
        await _store.UpdateEventAsync(id, sequence, item =>
        {
            item.Content = text;
            item.Status = "complete";
            return item;
        });
        Notify(id, sequence);
    }

    private async Task<WebEvent> AddEventAsync(Guid id, string type, string? role, string content, string? name = null, string? data = null, string status = "complete")
    {
        WebEvent item = await _store.AppendEventAsync(id, type, role, content, name, data, status);
        Notify(id, item.Sequence);
        return item;
    }

    private async Task SafeAsync(Guid id, Func<Task> action)
    {
        try { await action(); }
        catch (KeyNotFoundException) { /* the conversation was deleted */ }
        catch (Exception exception) { _logger.LogWarning(exception, "Recording an update for {ConversationId} failed.", id); }
    }

    // ---- Notifications -----------------------------------------------------

    private void Notify(Guid id, long sequence = 0) =>
        Publish(id, new WebStreamNotification("snapshot", sequence));

    private void Publish(Guid id, WebStreamNotification notification)
    {
        if (!_subscribers.TryGetValue(id, out ConcurrentDictionary<Guid, Channel<WebStreamNotification>>? subscribers)) return;
        foreach (Channel<WebStreamNotification> channel in subscribers.Values) channel.Writer.TryWrite(notification);
    }

    private void RemoveSubscriber(Guid conversationId, Guid subscriptionId)
    {
        if (!_subscribers.TryGetValue(conversationId, out ConcurrentDictionary<Guid, Channel<WebStreamNotification>>? subscribers)) return;
        if (subscribers.TryRemove(subscriptionId, out Channel<WebStreamNotification>? channel)) channel.Writer.TryComplete();
        if (subscribers.IsEmpty) _subscribers.TryRemove(new KeyValuePair<Guid, ConcurrentDictionary<Guid, Channel<WebStreamNotification>>>(conversationId, subscribers));
    }

    // ---- Helpers -----------------------------------------------------------

    public static IReadOnlyList<ConversationAttachment> NormalizeAttachments(IReadOnlyList<WebAttachmentRequest>? attachments)
    {
        if (attachments is null || attachments.Count == 0) return [];
        if (attachments.Count > MaxAttachments) throw new ArgumentException($"A message can contain at most {MaxAttachments} attachments.");

        List<ConversationAttachment> result = [];
        long totalBytes = 0;
        foreach (WebAttachmentRequest attachment in attachments)
        {
            if (attachment is null || string.IsNullOrWhiteSpace(attachment.Name) || string.IsNullOrWhiteSpace(attachment.MediaType) || string.IsNullOrWhiteSpace(attachment.ContentBase64))
                throw new ArgumentException("Each attachment requires a name, media type, and content.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(attachment.ContentBase64); }
            catch (FormatException) { throw new ArgumentException($"Attachment '{attachment.Name}' is not valid base64."); }
            totalBytes += bytes.LongLength;
            if (totalBytes > MaxAttachmentBytes) throw new ArgumentException("Attachments may not exceed 20 MB per message.");
            string name = Path.GetFileName(attachment.Name.Trim());
            if (name.Length is 0 or > 255) throw new ArgumentException("Attachment names must be 1–255 characters.");
            string mediaType = attachment.MediaType.Trim();
            string? text = attachment.TextContent;
            if (text is null && (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                                 mediaType is "application/json" or "application/xml" or "application/javascript"))
                text = System.Text.Encoding.UTF8.GetString(bytes);
            result.Add(new ConversationAttachment(name, mediaType, attachment.ContentBase64, text));
        }
        return result;
    }

    private static string Describe(Exception exception)
    {
        Exception root = exception is AggregateException { InnerExceptions.Count: 1 } aggregate ? aggregate.InnerExceptions[0] : exception;
        return string.IsNullOrWhiteSpace(root.Message) ? "The task failed." : root.Message;
    }

    private static int ReadInt(IConfiguration? configuration, string environmentKey, string settingKey, int fallback, int min, int max)
    {
        string? value = configuration?[environmentKey] ?? configuration?[settingKey];
        return int.TryParse(value, out int parsed) ? Math.Clamp(parsed, min, max) : fallback;
    }

    private sealed record AgentJob(Guid ConversationId, string Content, bool IsCommand, IReadOnlyList<ConversationAttachment> Attachments);

    private sealed class Lane
    {
        public object Sync { get; } = new();
        public Queue<AgentJob> Pending { get; } = new();
        public SemaphoreSlim RuntimeGate { get; } = new(1, 1);
        public bool Pumping { get; set; }
        public bool Removed { get; set; }
        public Task PumpTask { get; set; } = Task.CompletedTask;
        public CancellationTokenSource? Current { get; set; }
        public JobSlot? Slot { get; set; }
        public RuntimeState? Runtime { get; set; }
        public WebInteractionHandler? Interactions { get; set; }
        public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;
        public bool IsBusy
        {
            get { lock (Sync) return Pumping || Current is not null || Pending.Count > 0; }
        }
    }

    /// <summary>One unit of the server-wide concurrency limit, released while a job waits for input.</summary>
    private sealed class JobSlot(SemaphoreSlim semaphore)
    {
        private readonly object _sync = new();
        private bool _held;

        public async Task AcquireAsync(CancellationToken cancellationToken)
        {
            await semaphore.WaitAsync(cancellationToken);
            lock (_sync) _held = true;
        }

        public void Release()
        {
            lock (_sync)
            {
                if (!_held) return;
                _held = false;
            }
            semaphore.Release();
        }
    }

    private sealed class RuntimeState(StemCodeClient client, string fingerprint, WebInteractionHandler interactions)
    {
        public StemCodeClient Client { get; } = client;
        public string Fingerprint { get; } = fingerprint;
        public WebInteractionHandler Interactions { get; } = interactions;
        public string? SessionId { get; set; }
        public string? SentInstructions { get; set; }
        public long? ActiveAssistantSequence { get; set; }
        public string ActiveAssistantText { get; set; } = string.Empty;
        public bool ObservedAssistantText { get; set; }
        public object EventGate { get; } = new();
        public Task PendingEvents { get; set; } = Task.CompletedTask;
        public Dictionary<string, long> ToolSequences { get; } = new(StringComparer.Ordinal);
    }

    private sealed class WebInteractionHandler : IAgentInteractionHandler
    {
        private readonly Guid _conversationId;
        private readonly WebStateStore _store;
        private readonly Action _notify;
        private readonly Func<JobSlot?> _slot;
        private readonly WebSettings _settingsAtStart;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<string, PendingInteraction> _pending = new(StringComparer.Ordinal);

        public WebInteractionHandler(Guid conversationId, WebStateStore store, Action notify, Func<JobSlot?> slot, ILogger logger, WebSettings settingsAtStart)
        {
            _conversationId = conversationId;
            _store = store;
            _notify = notify;
            _slot = slot;
            _logger = logger;
            _settingsAtStart = settingsAtStart;
        }

        public async Task<T> ProvideSelectionAsync<T>(SelectionPromptRequest<T> request, CancellationToken cancellationToken)
        {
            if (request.Options.Count == 0) throw new InvalidOperationException("The selection prompt has no options.");
            string requestId = Guid.NewGuid().ToString("N");
            PendingInteraction pending = new(request.AllowCancellation);
            _pending[requestId] = pending;
            try
            {
                var options = request.Options.Select((option, index) => new
                {
                    id = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    label = option.Label,
                    description = option.Description,
                    section = option.Section
                }).ToArray();
                WebEvent item = await _store.AppendEventAsync(
                    _conversationId,
                    "interaction",
                    null,
                    request.Title,
                    "selection",
                    JsonSerializer.Serialize(new
                    {
                        requestId,
                        description = request.Description,
                        defaultIndex = request.DefaultIndex,
                        allowCancellation = request.AllowCancellation,
                        options
                    }, MetricsJson),
                    "pending");
                InteractionResolution resolution;
                try
                {
                    resolution = await WaitAsync(pending, request.AutoSelectAfter, cancellationToken);
                }
                catch (TimeoutException)
                {
                    int fallback = Math.Clamp(request.DefaultIndex, 0, request.Options.Count - 1);
                    await CompleteAsync(item.Sequence, request.Options[fallback].Label, "complete");
                    return request.Options[fallback].Value;
                }
                catch
                {
                    await CompleteAsync(item.Sequence, "Cancelled", "cancelled");
                    throw;
                }

                if (resolution.Cancel)
                {
                    await CompleteAsync(item.Sequence, "Cancelled", "cancelled");
                    throw new OperationCanceledException("Interaction cancelled by the user.");
                }
                if (!int.TryParse(resolution.OptionId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int selected) ||
                    selected < 0 || selected >= request.Options.Count)
                {
                    await CompleteAsync(item.Sequence, "Cancelled", "cancelled");
                    throw new InvalidOperationException("The selected option is not valid.");
                }
                if (request.Title == "Select provider API transport" &&
                    request.Options[selected].Value is StemCode.Domain.Models.OpenAiTransport transport)
                    await _store.SaveSelectedTransportAsync(_settingsAtStart, transport);

                await CompleteAsync(item.Sequence, request.Options[selected].Label, "complete");
                return request.Options[selected].Value;
            }
            finally { _pending.TryRemove(requestId, out _); }
        }

        public async Task<string> ProvideTextAsync(TextPromptRequest request, bool isSecret, CancellationToken cancellationToken)
        {
            string requestId = Guid.NewGuid().ToString("N");
            PendingInteraction pending = new(request.AllowCancellation);
            _pending[requestId] = pending;
            try
            {
                WebEvent item = await _store.AppendEventAsync(
                    _conversationId,
                    "interaction",
                    null,
                    request.Label,
                    isSecret ? "secret" : "text",
                    JsonSerializer.Serialize(new
                    {
                        requestId,
                        description = request.Description,
                        defaultValue = isSecret ? null : request.DefaultValue,
                        allowCancellation = request.AllowCancellation,
                        isSecret
                    }, MetricsJson),
                    "pending");
                InteractionResolution resolution;
                try
                {
                    resolution = await WaitAsync(pending, null, cancellationToken);
                }
                catch
                {
                    await CompleteAsync(item.Sequence, "Cancelled", "cancelled");
                    throw;
                }

                if (resolution.Cancel)
                {
                    await CompleteAsync(item.Sequence, "Cancelled", "cancelled");
                    throw new OperationCanceledException("Interaction cancelled by the user.");
                }
                string value = resolution.Text ?? request.DefaultValue ?? string.Empty;
                await CompleteAsync(item.Sequence, isSecret ? "Secret provided" : value, "complete");
                return value;
            }
            finally { _pending.TryRemove(requestId, out _); }
        }

        public bool Resolve(ResolveInteractionRequest resolution)
        {
            if (!_pending.TryGetValue(resolution.RequestId, out PendingInteraction? pending)) return false;
            if (resolution.Cancel && !pending.AllowCancellation) return false;
            return pending.Completion.TrySetResult(new InteractionResolution(resolution.OptionId, resolution.Text, resolution.Cancel));
        }

        public void CancelAll()
        {
            foreach (PendingInteraction pending in _pending.Values) pending.Completion.TrySetCanceled();
        }

        /// <summary>Waits for the browser, giving up this job's concurrency slot meanwhile.</summary>
        private async Task<InteractionResolution> WaitAsync(PendingInteraction pending, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            await _store.SetStatusAsync(_conversationId, "waiting-input");
            _notify();
            JobSlot? slot = _slot();
            slot?.Release();
            try
            {
                Task<InteractionResolution> wait = pending.Completion.Task.WaitAsync(cancellationToken);
                return timeout is { } delay ? await wait.WaitAsync(delay, cancellationToken) : await wait;
            }
            finally
            {
                if (slot is not null) await slot.AcquireAsync(cancellationToken);
            }
        }

        private async Task CompleteAsync(long sequence, string result, string status)
        {
            try
            {
                await _store.UpdateEventAsync(_conversationId, sequence, item =>
                {
                    item.Result = result;
                    item.Status = status;
                    return item;
                });
                _notify();
            }
            catch (KeyNotFoundException) { }
            catch (Exception exception) { _logger.LogWarning(exception, "Recording an interaction result failed."); }
        }

        private sealed class PendingInteraction(bool allowCancellation)
        {
            public TaskCompletionSource<InteractionResolution> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool AllowCancellation { get; } = allowCancellation;
        }
        private sealed record InteractionResolution(string? OptionId, string? Text, bool Cancel);
    }
}

public sealed record WebStreamNotification(string Kind, long Sequence = 0, string? Content = null);

public sealed class WebNotificationSubscription(ChannelReader<WebStreamNotification> reader, Action dispose) : IDisposable
{
    public ChannelReader<WebStreamNotification> Reader { get; } = reader;
    public void Dispose() => dispose();
}
