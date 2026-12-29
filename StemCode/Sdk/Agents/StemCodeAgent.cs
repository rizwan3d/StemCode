using System.Text.Json;
using StemCode.Application.Models;
using StemCode.Infrastructure.Storage;

namespace StemCode.Sdk;

/// <summary>
/// The built-in StemCode coding agent behind the <see cref="IStemAgent"/>
/// contract. Create one with <see cref="StemCodeClientBuilder.BuildAgent"/>.
/// Each session runs on its own isolated client, so sessions are independent
/// and can run concurrently.
/// </summary>
public sealed class StemCodeAgent : StemAgentBase
{
    private readonly StemCodeClientBuilder _template;

    internal StemCodeAgent(
        StemCodeClientBuilder template,
        string? name,
        string? id,
        string? description,
        StemAgentMiddlewarePipeline? pipeline = null)
        : base(name ?? "StemCode", id, description, pipeline)
    {
        _template = template ?? throw new ArgumentNullException(nameof(template));
    }

    /// <summary>Raised when a session's client is created, so callers can subscribe to its progress events.</summary>
    public event EventHandler<StemCodeClientCreatedEventArgs>? ClientCreated;

    public override async ValueTask<StemSession> CreateSessionAsync(CancellationToken cancellationToken = default)
    {
        StemCodeClient client = _template.BuildForSnapshot(snapshot: null);
        try
        {
            StemCodeSession info = await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            StemCodeAgentSession session = new(Id, client, info, client.CaptureSnapshot());
            ClientCreated?.Invoke(this, new StemCodeClientCreatedEventArgs(session, client));
            return session;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    protected override async Task<StemResponse> RunCoreAsync(
        StemRequest request,
        StemSession session,
        CancellationToken cancellationToken)
    {
        StemCodeAgentSession agentSession = AsAgentSession(session);
        StemCodeClient client = await EnsureClientAsync(agentSession, cancellationToken).ConfigureAwait(false);
        StemRunOptions options = request.Options ?? new StemRunOptions();

        StructuredOutputSchema? schema = options.ResponseSchema is null
            ? null
            : StructuredOutputSchema.Parse(options.ResponseSchema);

        EventHandler<Events.AssistantMessageChunkEventArgs>? chunkHandler = options.OnAssistantText is null
            ? null
            : (_, e) => options.OnAssistantText(e.Text);
        if (chunkHandler is not null)
        {
            client.AssistantMessageChunkReceived += chunkHandler;
        }

        // The turn result only sometimes carries reasoning; the progress events always do.
        System.Text.StringBuilder streamedReasoning = new();
        EventHandler<Events.AssistantReasoningEventArgs> reasoningHandler = (_, e) =>
        {
            lock (streamedReasoning)
            {
                streamedReasoning.Append(e.ReasoningText);
            }
        };
        client.ReasoningReceived += reasoningHandler;

        try
        {
            using IDisposable overrides = client.ApplyRunOverrides(
                options.ModelId,
                options.ReasoningEffort is { } effort ? ReasoningEffortNames.ToOption(effort) : null,
                options.ThinkingEnabled is { } thinking
                    ? (thinking ? ThinkingModeOptions.On : ThinkingModeOptions.Off)
                    : null);

            string prompt = ComposePrompt(request.Prompt, options.AdditionalInstructions, schema);
            ConversationTurnResult result = await client
                .RunTurnAsync(prompt, request.Attachments, cancellationToken)
                .ConfigureAwait(false);
            string text = result.ResponseText;

            if (schema is not null)
            {
                int attempts = Math.Max(1, options.MaxStructuredOutputAttempts);
                StructuredOutputValidationResult validation = schema.Validate(text);
                for (int attempt = 1; !validation.IsValid && attempt < attempts; attempt++)
                {
                    result = await client
                        .RunTurnAsync(schema.CreateCorrectionPrompt(validation.Errors), cancellationToken)
                        .ConfigureAwait(false);
                    validation = schema.Validate(result.ResponseText);
                }

                if (!validation.IsValid)
                {
                    throw new StemStructuredOutputException(result.ResponseText, validation.Errors);
                }

                text = validation.NormalizedJson!;
            }

            string? reasoning = result.ReasoningText;
            if (string.IsNullOrWhiteSpace(reasoning))
            {
                lock (streamedReasoning)
                {
                    reasoning = streamedReasoning.Length == 0 ? null : streamedReasoning.ToString().Trim();
                }
            }

            return new StemResponse(text)
            {
                Reasoning = reasoning,
                Usage = StemUsage.FromMetrics(result.Metrics),
                TurnResult = result
            };
        }
        finally
        {
            client.ReasoningReceived -= reasoningHandler;
            if (chunkHandler is not null)
            {
                client.AssistantMessageChunkReceived -= chunkHandler;
            }

            agentSession.Snapshot = client.CaptureSnapshot();
        }
    }

    protected override ValueTask<string?> SerializeSessionStateAsync(
        StemSession session,
        CancellationToken cancellationToken)
    {
        StemCodeAgentSession agentSession = AsAgentSession(session);
        return ValueTask.FromResult<string?>(JsonSerializer.Serialize(
            agentSession.Snapshot,
            ConversationSectionStorageJsonContext.Default.ConversationSectionSnapshot));
    }

    protected override ValueTask<StemSession> RestoreSessionAsync(
        string sessionId,
        string? state,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            throw new ArgumentException("The serialized session has no conversation state.", nameof(state));
        }

        ConversationSectionSnapshot snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize(
                    state,
                    ConversationSectionStorageJsonContext.Default.ConversationSectionSnapshot)
                ?? throw new ArgumentException("The serialized session has no conversation state.", nameof(state));
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("The serialized session state is not valid.", nameof(state), exception);
        }

        if (!string.Equals(snapshot.SectionId, sessionId, StringComparison.Ordinal))
        {
            snapshot = WithSectionId(snapshot, sessionId);
        }

        return ValueTask.FromResult<StemSession>(new StemCodeAgentSession(Id, client: null, info: null, snapshot));
    }

    private static StemCodeAgentSession AsAgentSession(StemSession session)
    {
        return session as StemCodeAgentSession
            ?? throw new ArgumentException(
                $"{nameof(StemCodeAgent)} requires a session it created.",
                nameof(session));
    }

    private static ConversationSectionSnapshot WithSectionId(ConversationSectionSnapshot source, string sectionId)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return new ConversationSectionSnapshot(
            sectionId,
            source.Title,
            now,
            now,
            source.ProviderProfile,
            source.ActiveModelId,
            source.AvailableModelIds,
            source.Turns,
            source.TotalEstimatedOutputTokens,
            source.PendingExecutionPlan,
            source.AgentProfileName,
            source.ReasoningEffort,
            source.ThinkingMode,
            source.SessionState,
            source.WorkspacePath,
            source.ModelContextWindowTokens,
            source.ModelContextMetadata,
            source.ActiveProviderName,
            parentSessionId: null);
    }

    private async Task<StemCodeClient> EnsureClientAsync(
        StemCodeAgentSession session,
        CancellationToken cancellationToken)
    {
        if (session.Client is { } existing)
        {
            return existing;
        }

        StemCodeClient client = _template.BuildForSnapshot(session.Snapshot);
        try
        {
            session.Info = await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        session.Client = client;
        ClientCreated?.Invoke(this, new StemCodeClientCreatedEventArgs(session, client));
        return client;
    }

    private static string ComposePrompt(
        string prompt,
        string? additionalInstructions,
        StructuredOutputSchema? schema)
    {
        if (string.IsNullOrWhiteSpace(additionalInstructions) && schema is null)
        {
            return prompt;
        }

        List<string> sections = [prompt];
        if (!string.IsNullOrWhiteSpace(additionalInstructions))
        {
            sections.Add(additionalInstructions.Trim());
        }

        if (schema is not null)
        {
            sections.Add(schema.CreateSystemPromptInstruction());
        }

        return string.Join("\n\n", sections);
    }
}

/// <summary>A session of a <see cref="StemCodeAgent"/>, backed by its own isolated client.</summary>
public sealed class StemCodeAgentSession : StemSession
{
    internal StemCodeAgentSession(
        string agentId,
        StemCodeClient? client,
        StemCodeSession? info,
        ConversationSectionSnapshot snapshot)
        : base(snapshot.SectionId, agentId)
    {
        Client = client;
        Info = info;
        Snapshot = snapshot;
    }

    /// <summary>Session details from the most recent initialization, if the session is live.</summary>
    public StemCodeSession? Info { get; internal set; }

    /// <summary>Number of completed and pending turns in the conversation.</summary>
    public int TurnCount => Snapshot.Turns.Count;

    internal StemCodeClient? Client { get; set; }

    internal ConversationSectionSnapshot Snapshot { get; set; }

    protected override async ValueTask DisposeCoreAsync()
    {
        if (Client is { } client)
        {
            Client = null;
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Carries the client created for a <see cref="StemCodeAgent"/> session.</summary>
public sealed class StemCodeClientCreatedEventArgs(StemSession session, StemCodeClient client) : EventArgs
{
    public StemSession Session { get; } = session;

    public StemCodeClient Client { get; } = client;
}
