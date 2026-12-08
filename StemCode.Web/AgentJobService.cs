using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Sdk;

namespace StemCode.Web;

public sealed class AgentJobService : BackgroundService
{
    private readonly Channel<AgentJob> _queue = Channel.CreateUnbounded<AgentJob>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
    private readonly ConcurrentDictionary<Guid, RuntimeState> _runtimes = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, Channel<WebStreamNotification>>> _subscribers = new();
    private static readonly JsonSerializerOptions MetricsJson = new(JsonSerializerDefaults.Web);
    private readonly WebStateStore _store;
    private readonly ILogger<AgentJobService> _logger;

    public AgentJobService(WebStateStore store, ILogger<AgentJobService> logger)
    {
        _store = store;
        _logger = logger;
    }

    public async Task EnqueuePromptAsync(Guid conversationId, string prompt, IReadOnlyList<WebAttachmentRequest>? attachments = null)
    {
        IReadOnlyList<ConversationAttachment> normalizedAttachments = NormalizeAttachments(attachments);
        string? attachmentData = normalizedAttachments.Count == 0
            ? null
            : JsonSerializer.Serialize(normalizedAttachments.Select(item => new { item.Name, item.MediaType }));
        await _store.AppendEventAsync(conversationId, "message", "user", prompt, data: attachmentData);
        await _store.SetStatusAsync(conversationId, "queued");
        await _queue.Writer.WriteAsync(new AgentJob(conversationId, prompt, false, normalizedAttachments));
        Notify(conversationId);
    }

    public async Task EnqueueCommandAsync(Guid conversationId, string command)
    {
        await _store.AppendEventAsync(conversationId, "message", "user", command, name: "command");
        await _store.SetStatusAsync(conversationId, "queued");
        await _queue.Writer.WriteAsync(new AgentJob(conversationId, command, true, []));
        Notify(conversationId);
    }

    public async Task<bool> ResolveInteractionAsync(Guid conversationId, ResolveInteractionRequest request)
    {
        if (!_runtimes.TryGetValue(conversationId, out RuntimeState? runtime)) return false;
        bool resolved = runtime.Interactions.Resolve(request);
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

    public bool IsActive(Guid conversationId) => _running.ContainsKey(conversationId);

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

    public bool Stop(Guid conversationId)
    {
        if (!_running.TryGetValue(conversationId, out CancellationTokenSource? cancellation)) return false;
        cancellation.Cancel();
        return true;
    }

    public WebNotificationSubscription Subscribe(Guid conversationId)
    {
        Guid subscriptionId = Guid.NewGuid();
        Channel<WebStreamNotification> channel = Channel.CreateBounded<WebStreamNotification>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false
        });
        ConcurrentDictionary<Guid, Channel<WebStreamNotification>> subscribers =
            _subscribers.GetOrAdd(conversationId, _ => new());
        subscribers[subscriptionId] = channel;
        return new WebNotificationSubscription(channel.Reader, () => RemoveSubscriber(conversationId, subscriptionId));
    }

    public async Task ForgetAsync(Guid conversationId)
    {
        Stop(conversationId);
        if (_runtimes.TryRemove(conversationId, out RuntimeState? runtime)) await runtime.Client.DisposeAsync();
        if (_subscribers.TryRemove(conversationId, out ConcurrentDictionary<Guid, Channel<WebStreamNotification>>? subscribers))
            foreach (Channel<WebStreamNotification> channel in subscribers.Values) channel.Writer.TryComplete();
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        return Task.WhenAll(Enumerable.Range(0, workers).Select(_ => WorkerAsync(stoppingToken)));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (CancellationTokenSource source in _running.Values) source.Cancel();
        await base.StopAsync(cancellationToken);
        foreach (RuntimeState runtime in _runtimes.Values) await runtime.Client.DisposeAsync();
    }

    private async Task WorkerAsync(CancellationToken stoppingToken)
    {
        await foreach (AgentJob job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            if (!_running.TryAdd(job.ConversationId, linked))
            {
                await _queue.Writer.WriteAsync(job, stoppingToken);
                await Task.Delay(150, stoppingToken);
                continue;
            }

            try { await RunJobAsync(job, linked.Token); }
            catch (OperationCanceledException)
            {
                await AddEventAsync(job.ConversationId, "status", null, linked.IsCancellationRequested ? "Execution stopped." : "Interaction cancelled.", status: "cancelled");
                await _store.SetStatusAsync(job.ConversationId, "cancelled");
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "StemCode web job {ConversationId} failed", job.ConversationId);
                await AddEventAsync(job.ConversationId, "status", null, exception.Message, status: "error");
                await _store.SetStatusAsync(job.ConversationId, "failed");
            }
            finally
            {
                _running.TryRemove(job.ConversationId, out _);
                Notify(job.ConversationId);
            }
        }
    }

    private async Task RunJobAsync(AgentJob job, CancellationToken cancellationToken)
    {
        WebConversation conversation = await _store.GetConversationAsync(job.ConversationId)
            ?? throw new KeyNotFoundException("Conversation was deleted.");
        (WebSettings settings, string apiKey) = await _store.GetSettingsAsync();
        await _store.SetStatusAsync(job.ConversationId, "running");
        Notify(job.ConversationId);

        string fingerprint = RuntimeFingerprint(settings, apiKey, conversation.Workspace);
        RuntimeState runtime = await GetRuntimeAsync(job.ConversationId, conversation, settings, apiKey, fingerprint, cancellationToken);

        if (job.IsCommand)
        {
            var result = await runtime.Client.RunCommandAsync(job.Content, cancellationToken);
            runtime.SessionId = result.SessionInfo.SessionId;
            await _store.UpdateAvailableModelsAsync(settings.Provider, result.SessionInfo.ModelId, result.SessionInfo.AvailableModelIds);
            await AddEventAsync(
                job.ConversationId,
                "message",
                "assistant",
                result.CommandResult.Message ?? "Command completed.",
                name: "command-result");
            await AddEventAsync(
                job.ConversationId,
                "status",
                null,
                $"{result.SessionInfo.ProviderName} · {result.SessionInfo.ModelId} · {result.SessionInfo.AgentProfileName}",
                name: "session");
        }
        else
        {
            await DrainEventsAsync(runtime);
            runtime.ActiveAssistantSequence = null;
            runtime.ActiveAssistantText = string.Empty;
            runtime.ToolSequences.Clear();
            string instructions = ComposeInstructions(settings.CustomInstructions, conversation.Instructions);
            string prompt = ApplyInstructions(job.Content, instructions, runtime.SentInstructions);
            ConversationTurnResult result = await runtime.Client.RunTurnAsync(prompt, job.Attachments, cancellationToken);
            runtime.SentInstructions = instructions;
            await DrainEventsAsync(runtime);

            if (runtime.ActiveAssistantSequence is not null)
            {
                await CompleteAssistantSegmentAsync(job.ConversationId, runtime);
            }
            else if (!string.IsNullOrWhiteSpace(result.ResponseText))
            {
                await AddEventAsync(job.ConversationId, "message", "assistant", result.ResponseText);
            }
            if (result.Metrics is { } metrics)
            {
                await AddEventAsync(job.ConversationId, "metrics", null, JsonSerializer.Serialize(new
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
            Notify(job.ConversationId);
        }

        await _store.SetStatusAsync(job.ConversationId, "idle", runtime.SessionId);
        Notify(job.ConversationId);
    }

    private async Task<RuntimeState> GetRuntimeAsync(Guid id, WebConversation conversation, WebSettings settings, string apiKey, string fingerprint, CancellationToken cancellationToken)
    {
        if (_runtimes.TryGetValue(id, out RuntimeState? existing) && existing.Fingerprint == fingerprint) return existing;
        if (existing is not null)
        {
            _runtimes.TryRemove(id, out _);
            await existing.Client.DisposeAsync();
        }

        WebInteractionHandler interactions = new(
            id,
            _store,
            () => Notify(id));
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseProvider(CreateProfile(settings), apiKey, settings.Model)
            .WithWorkspace(conversation.Workspace)
            .WithProfile(settings.Profile)
            .WithThinkingMode(settings.ThinkingMode)
            .WithReasoningEffort(settings.ReasoningEffort)
            .UseInteractionHandler(interactions)
            .UseStemCodeSystemPrompt();

        if (settings.AutoApproveTools) builder.AutoApproveTools();
        if (settings.ProductTelemetry) builder.EnableProductTelemetry();
        if (!string.IsNullOrWhiteSpace(conversation.SessionId)) builder.ResumeSession(conversation.SessionId);

        StemCodeClient client = builder.Build();
        RuntimeState runtime = new(client, fingerprint, interactions);
        WireEvents(id, runtime, settings.ShowReasoning);
        StemCodeSession session = await client.InitializeAsync(cancellationToken);
        runtime.SessionId = session.SessionId;
        _runtimes[id] = runtime;
        await _store.UpdateAvailableModelsAsync(settings.Provider, session.ModelId, session.AvailableModelIds);
        await AddEventAsync(id, "status", null, $"{session.ProviderName} · {session.ModelId} · {session.AgentProfileName}", name: "session");
        return runtime;
    }

    private static AgentProviderProfile CreateProfile(WebSettings settings)
    {
        if (!Enum.TryParse(settings.Provider, true, out ProviderKind provider))
            throw new InvalidOperationException($"Unknown provider '{settings.Provider}'.");
        string? baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? provider.GetManagedBaseUrl() : settings.BaseUrl;
        return new AgentProviderProfile(provider, baseUrl, OpenAiTransport.ChatCompletions);
    }

    private void WireEvents(Guid id, RuntimeState runtime, bool showReasoning)
    {
        runtime.Client.AssistantMessageChunkReceived += (_, args) => QueueAssistantChunk(id, runtime, args.Text);
        runtime.Client.ReasoningReceived += (_, args) =>
        {
            if (showReasoning)
                QueueEvent(runtime, async () =>
                {
                    await CompleteAssistantSegmentAsync(id, runtime);
                    await AddEventAsync(id, "reasoning", "assistant", args.ReasoningText);
                });
        };
        runtime.Client.ToolCallsStarted += (_, args) =>
        {
            foreach (ConversationToolCall call in args.ToolCalls)
                QueueEvent(runtime, async () =>
                {
                    await CompleteAssistantSegmentAsync(id, runtime);
                    WebEvent item = await AddEventAsync(id, "tool", null, call.ArgumentsJson, call.Name, call.Id, "running");
                    runtime.ToolSequences[call.Id] = item.Sequence;
                });
        };
        runtime.Client.ToolResultsReceived += (_, args) =>
        {
            foreach (ToolInvocationResult result in args.Results.Results)
                QueueEvent(runtime, async () =>
                {
                    await CompleteAssistantSegmentAsync(id, runtime);
                    string status = result.Result.IsSuccess ? "complete" : "error";
                    if (runtime.ToolSequences.TryGetValue(result.ToolCallId, out long sequence))
                    {
                        await _store.UpdateEventAsync(id, sequence, item =>
                        {
                            item.Result = result.ToDisplayText();
                            item.Status = status;
                            return item;
                        });
                        Notify(id, sequence);
                    }
                    else
                    {
                        await AddEventAsync(id, "tool-result", null, result.ToDisplayText(), result.ToolName, result.ToolCallId, status);
                    }
                });
        };
        runtime.Client.ExecutionPlanUpdated += (_, args) => QueueEvent(runtime, async () =>
        {
            await CompleteAssistantSegmentAsync(id, runtime);
            await AddEventAsync(id, "plan", null, JsonSerializer.Serialize(args.Progress));
        });
        runtime.Client.ProviderRetry += (_, args) => QueueEvent(runtime, async () =>
        {
            await CompleteAssistantSegmentAsync(id, runtime);
            await AddEventAsync(id, "status", null, JsonSerializer.Serialize(args.Progress), "retry");
        });
        runtime.Client.StatusMessage += (_, args) => QueueEvent(runtime, async () =>
        {
            await CompleteAssistantSegmentAsync(id, runtime);
            string severity = args.Severity.ToString().ToLowerInvariant();
            await AddEventAsync(id, "status", null, args.Message, severity, status: severity);
        });
    }

    private void QueueAssistantChunk(Guid id, RuntimeState runtime, string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        QueueEvent(runtime, async () =>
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
            // Publish the accumulated text instead of only the latest token. This
            // keeps the browser update idempotent if an SSE snapshot and a live
            // update cross while either side is catching up.
            Publish(id, new WebStreamNotification("assistant-delta", sequence, text));
        });
    }

    private static void QueueEvent(RuntimeState runtime, Func<Task> action)
    {
        lock (runtime.EventGate)
            runtime.PendingEvents = RunAfterAsync(runtime.PendingEvents, action);
    }

    private static async Task RunAfterAsync(Task previous, Func<Task> action)
    {
        await previous;
        await action();
    }

    private static Task DrainEventsAsync(RuntimeState runtime)
    {
        lock (runtime.EventGate) return runtime.PendingEvents;
    }

    private async Task CompleteAssistantSegmentAsync(Guid id, RuntimeState runtime)
    {
        if (runtime.ActiveAssistantSequence is not long sequence) return;
        await _store.UpdateEventAsync(id, sequence, item =>
        {
            item.Content = runtime.ActiveAssistantText;
            item.Status = "complete";
            return item;
        });
        runtime.ActiveAssistantSequence = null;
        runtime.ActiveAssistantText = string.Empty;
        Notify(id, sequence);
    }

    private async Task<WebEvent> AddEventAsync(Guid id, string type, string? role, string content, string? name = null, string? data = null, string status = "complete")
    {
        WebEvent item = await _store.AppendEventAsync(id, type, role, content, name, data, status);
        Notify(id, item.Sequence);
        return item;
    }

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

    private static IReadOnlyList<ConversationAttachment> NormalizeAttachments(IReadOnlyList<WebAttachmentRequest>? attachments)
    {
        if (attachments is null || attachments.Count == 0) return [];
        if (attachments.Count > 10) throw new ArgumentException("A message can contain at most 10 attachments.");

        List<ConversationAttachment> result = [];
        long totalBytes = 0;
        foreach (WebAttachmentRequest attachment in attachments)
        {
            if (string.IsNullOrWhiteSpace(attachment.Name) || string.IsNullOrWhiteSpace(attachment.MediaType) || string.IsNullOrWhiteSpace(attachment.ContentBase64))
                throw new ArgumentException("Each attachment requires a name, media type, and content.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(attachment.ContentBase64); }
            catch (FormatException) { throw new ArgumentException($"Attachment '{attachment.Name}' is not valid base64."); }
            totalBytes += bytes.LongLength;
            if (totalBytes > 20 * 1024 * 1024) throw new ArgumentException("Attachments may not exceed 20 MB per message.");
            string? text = attachment.TextContent;
            if (text is null && (attachment.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
                                 attachment.MediaType is "application/json" or "application/xml" or "application/javascript"))
                text = System.Text.Encoding.UTF8.GetString(bytes);
            result.Add(new ConversationAttachment(attachment.Name, attachment.MediaType, attachment.ContentBase64, text));
        }
        return result;
    }

    private sealed record AgentJob(Guid ConversationId, string Content, bool IsCommand, IReadOnlyList<ConversationAttachment> Attachments);
    private sealed class RuntimeState(StemCodeClient client, string fingerprint, WebInteractionHandler interactions)
    {
        public StemCodeClient Client { get; } = client;
        public string Fingerprint { get; } = fingerprint;
        public WebInteractionHandler Interactions { get; } = interactions;
        public string? SessionId { get; set; }
        public string? SentInstructions { get; set; }
        public long? ActiveAssistantSequence { get; set; }
        public string ActiveAssistantText { get; set; } = string.Empty;
        public object EventGate { get; } = new();
        public Task PendingEvents { get; set; } = Task.CompletedTask;
        public Dictionary<string, long> ToolSequences { get; } = new(StringComparer.Ordinal);
    }

    private sealed class WebInteractionHandler : IAgentInteractionHandler
    {
        private readonly Guid _conversationId;
        private readonly WebStateStore _store;
        private readonly Action _notify;
        private readonly ConcurrentDictionary<string, PendingInteraction> _pending = new(StringComparer.Ordinal);

        public WebInteractionHandler(Guid conversationId, WebStateStore store, Action notify)
        {
            _conversationId = conversationId;
            _store = store;
            _notify = notify;
        }

        public async Task<T> ProvideSelectionAsync<T>(SelectionPromptRequest<T> request, CancellationToken cancellationToken)
        {
            string requestId = Guid.NewGuid().ToString("N");
            TaskCompletionSource<InteractionResolution> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingInteraction pending = new(completion, request.AllowCancellation);
            _pending[requestId] = pending;
            var options = request.Options.Select((option, index) => new
            {
                id = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                option.Label,
                option.Description,
                option.Section
            }).ToArray();
            WebEvent item = await _store.AppendEventAsync(
                _conversationId,
                "interaction",
                null,
                request.Title,
                "selection",
                JsonSerializer.Serialize(new { requestId, request.Description, request.DefaultIndex, request.AllowCancellation, options }),
                "pending");
            pending.Sequence = item.Sequence;
            await _store.SetStatusAsync(_conversationId, "waiting-input");
            _notify();

            using CancellationTokenRegistration registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            try
            {
                InteractionResolution resolution = request.AutoSelectAfter is { } delay
                    ? await completion.Task.WaitAsync(delay, cancellationToken)
                    : await completion.Task;
                if (resolution.Cancel) throw new OperationCanceledException("Interaction cancelled by the user.", cancellationToken);
                if (!int.TryParse(resolution.OptionId, out int selected) || selected < 0 || selected >= request.Options.Count)
                    throw new InvalidOperationException("The selected option is not valid.");
                await CompleteAsync(item.Sequence, request.Options[selected].Label, "complete");
                return request.Options[selected].Value;
            }
            catch (TimeoutException)
            {
                int selected = Math.Clamp(request.DefaultIndex, 0, request.Options.Count - 1);
                await CompleteAsync(item.Sequence, request.Options[selected].Label, "complete");
                return request.Options[selected].Value;
            }
            catch
            {
                await CompleteAsync(item.Sequence, "Cancelled", "cancelled");
                throw;
            }
            finally { _pending.TryRemove(requestId, out _); }
        }

        public async Task<string> ProvideTextAsync(TextPromptRequest request, bool isSecret, CancellationToken cancellationToken)
        {
            string requestId = Guid.NewGuid().ToString("N");
            TaskCompletionSource<InteractionResolution> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            PendingInteraction pending = new(completion, request.AllowCancellation);
            _pending[requestId] = pending;
            WebEvent item = await _store.AppendEventAsync(
                _conversationId,
                "interaction",
                null,
                request.Label,
                isSecret ? "secret" : "text",
                JsonSerializer.Serialize(new { requestId, request.Description, request.DefaultValue, request.AllowCancellation, isSecret }),
                "pending");
            pending.Sequence = item.Sequence;
            await _store.SetStatusAsync(_conversationId, "waiting-input");
            _notify();

            using CancellationTokenRegistration registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            try
            {
                InteractionResolution resolution = await completion.Task;
                if (resolution.Cancel) throw new OperationCanceledException("Interaction cancelled by the user.", cancellationToken);
                string value = resolution.Text ?? request.DefaultValue ?? string.Empty;
                await CompleteAsync(item.Sequence, isSecret ? "Secret provided" : value, "complete");
                return value;
            }
            catch
            {
                await CompleteAsync(item.Sequence, "Cancelled", "cancelled");
                throw;
            }
            finally { _pending.TryRemove(requestId, out _); }
        }

        public bool Resolve(ResolveInteractionRequest resolution)
        {
            if (!_pending.TryGetValue(resolution.RequestId, out PendingInteraction? pending)) return false;
            if (resolution.Cancel && !pending.AllowCancellation) return false;
            return pending.Completion.TrySetResult(new InteractionResolution(resolution.OptionId, resolution.Text, resolution.Cancel));
        }

        private async Task CompleteAsync(long sequence, string result, string status)
        {
            await _store.UpdateEventAsync(_conversationId, sequence, item =>
            {
                item.Result = result;
                item.Status = status;
                return item;
            });
            _notify();
        }

        private sealed class PendingInteraction(TaskCompletionSource<InteractionResolution> completion, bool allowCancellation)
        {
            public TaskCompletionSource<InteractionResolution> Completion { get; } = completion;
            public bool AllowCancellation { get; } = allowCancellation;
            public long Sequence { get; set; }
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
