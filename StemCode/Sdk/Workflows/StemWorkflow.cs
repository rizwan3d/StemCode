using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace StemCode.Sdk.Workflows;

/// <summary>
/// An executable graph of typed steps. Runs in supersteps: every step with a
/// pending message runs concurrently, then outputs are routed along edges to
/// form the next superstep. A checkpoint is taken after every superstep, a
/// step can suspend the run to wait for external input, and a run resumes
/// from any checkpoint. Build one with <see cref="StemWorkflowBuilder"/>.
/// </summary>
public sealed class StemWorkflow
{
    private const int CheckpointVersion = 1;
    private readonly IReadOnlyDictionary<string, StemExecutor> _executors;
    private readonly IReadOnlyList<WorkflowEdge> _edges;
    private readonly ILookup<string, WorkflowEdge> _edgesBySource;
    private readonly JsonSerializerOptions _jsonOptions;

    internal StemWorkflow(
        string name,
        StemExecutor start,
        IReadOnlyDictionary<string, StemExecutor> executors,
        IReadOnlyList<WorkflowEdge> edges,
        JsonSerializerOptions jsonOptions)
    {
        Name = name;
        Start = start;
        _executors = executors;
        _edges = edges;
        _edgesBySource = edges
            .SelectMany(static edge => edge.Sources.Select(source => (source, edge)))
            .ToLookup(static pair => pair.source, static pair => pair.edge, StringComparer.Ordinal);
        _jsonOptions = jsonOptions;
    }

    public string Name { get; }

    /// <summary>The step that receives the workflow input.</summary>
    public StemExecutor Start { get; }

    public IReadOnlyCollection<StemExecutor> Executors => _executors.Values.ToArray();

    /// <summary>Starts a new run.</summary>
    public Task<StemWorkflowRunResult> RunAsync<TInput>(
        TInput input,
        StemWorkflowRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (input is null ? Start.InputType.IsValueType : !Start.InputType.IsInstanceOfType(input))
        {
            throw new ArgumentException(
                $"Start step '{Start.Id}' accepts {Start.InputType.Name}, not {typeof(TInput).Name}.",
                nameof(input));
        }

        options ??= new StemWorkflowRunOptions();
        WorkflowRunState state = new()
        {
            RunId = string.IsNullOrWhiteSpace(options.RunId) ? Guid.NewGuid().ToString("N") : options.RunId.Trim()
        };
        state.Pending.Add(new WorkflowMessage(Start.Id, input));
        return ExecuteAsync(state, options, cancellationToken);
    }

    /// <summary>
    /// Continues a run from a checkpoint, supplying answers to pending input
    /// requests by key. Also retries a superstep after a failure.
    /// </summary>
    public Task<StemWorkflowRunResult> ResumeAsync(
        StemWorkflowCheckpoint checkpoint,
        IReadOnlyDictionary<string, string>? responses = null,
        StemWorkflowRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (!string.Equals(checkpoint.WorkflowName, Name, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The checkpoint belongs to workflow '{checkpoint.WorkflowName}', not '{Name}'.",
                nameof(checkpoint));
        }

        WorkflowRunState state = checkpoint.Data.Restore(checkpoint.RunId, checkpoint.Superstep);
        foreach ((string key, string value) in responses ?? new Dictionary<string, string>())
        {
            state.Responses[key] = value;
        }

        state.PendingRequests = [];
        return ExecuteAsync(state, options ?? new StemWorkflowRunOptions(), cancellationToken);
    }

    /// <summary>Loads a saved checkpoint from a store and resumes from it.</summary>
    public async Task<StemWorkflowRunResult> ResumeAsync(
        string runId,
        string checkpointId,
        IStemWorkflowCheckpointStore store,
        IReadOnlyDictionary<string, string>? responses = null,
        StemWorkflowRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        string serialized = await store.LoadAsync(runId, checkpointId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Checkpoint '{checkpointId}' of run '{runId}' was not found.");
        options = (options ?? new StemWorkflowRunOptions()) with { CheckpointStore = options?.CheckpointStore ?? store };
        return await ResumeAsync(DeserializeCheckpoint(serialized), responses, options, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Serializes a checkpoint to JSON. Step values use the builder's JSON options.</summary>
    public string SerializeCheckpoint(StemWorkflowCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        WorkflowCheckpointData data = checkpoint.Data;
        WorkflowCheckpointDocument document = new(
            CheckpointVersion,
            checkpoint.CheckpointId,
            checkpoint.WorkflowName,
            checkpoint.RunId,
            checkpoint.Superstep,
            checkpoint.CreatedAtUtc,
            [.. data.Pending.Select(message => new WorkflowMessageDocument(
                message.TargetId,
                ToElement(message.Value, GetExecutor(message.TargetId).InputType)))],
            [.. data.FanInBuffers.Select(pair => new WorkflowFanInDocument(
                pair.Key,
                [.. pair.Value.Select(item => new WorkflowOutputDocument(
                    item.Key,
                    ToElement(item.Value, GetExecutor(item.Key).OutputType)))]))],
            [.. data.Outputs.Select(output => new WorkflowOutputDocument(
                output.ExecutorId,
                ToElement(output.Value, GetExecutor(output.ExecutorId).OutputType)))],
            new Dictionary<string, string>(data.SharedState, StringComparer.Ordinal),
            new Dictionary<string, string>(data.Responses, StringComparer.Ordinal),
            [.. data.PendingRequests]);
        return JsonSerializer.Serialize(document, StemWorkflowCheckpointJsonContext.Default.WorkflowCheckpointDocument);
    }

    /// <summary>Restores a checkpoint produced by <see cref="SerializeCheckpoint"/> for this workflow.</summary>
    public StemWorkflowCheckpoint DeserializeCheckpoint(string serializedCheckpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serializedCheckpoint);
        WorkflowCheckpointDocument document;
        try
        {
            document = JsonSerializer.Deserialize(
                    serializedCheckpoint,
                    StemWorkflowCheckpointJsonContext.Default.WorkflowCheckpointDocument)
                ?? throw new ArgumentException("The checkpoint is empty.", nameof(serializedCheckpoint));
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("The checkpoint is not valid JSON.", nameof(serializedCheckpoint), exception);
        }

        if (document.Version > CheckpointVersion)
        {
            throw new NotSupportedException($"Checkpoint version {document.Version} is not supported.");
        }

        if (!string.Equals(document.WorkflowName, Name, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The checkpoint belongs to workflow '{document.WorkflowName}', not '{Name}'.",
                nameof(serializedCheckpoint));
        }

        WorkflowCheckpointData data = new(
            [.. (document.Pending ?? []).Select(message => new WorkflowMessage(
                message.TargetId,
                FromElement(message.Value, GetExecutor(message.TargetId).InputType)))],
            (document.FanIns ?? []).ToDictionary(
                static fanIn => fanIn.Edge,
                fanIn => fanIn.Received.ToDictionary(
                    item => item.ExecutorId,
                    item => FromElement(item.Value, GetExecutor(item.ExecutorId).OutputType),
                    StringComparer.Ordinal)),
            [.. (document.Outputs ?? []).Select(output => new StemWorkflowOutput(
                output.ExecutorId,
                FromElement(output.Value, GetExecutor(output.ExecutorId).OutputType)))],
            document.SharedState ?? [],
            document.Responses ?? [],
            document.PendingRequests ?? []);
        return new StemWorkflowCheckpoint(document, data);
    }

    private async Task<StemWorkflowRunResult> ExecuteAsync(
        WorkflowRunState state,
        StemWorkflowRunOptions options,
        CancellationToken cancellationToken)
    {
        StemWorkflowCheckpoint checkpoint = await SaveCheckpointAsync(state, options, cancellationToken)
            .ConfigureAwait(false);

        while (state.Pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.Superstep >= options.MaxSupersteps)
            {
                throw new InvalidOperationException(
                    $"Workflow '{Name}' exceeded {options.MaxSupersteps} supersteps. Check for an unbounded loop.");
            }

            List<WorkflowMessage> batch = state.Pending;
            List<StemWorkflowInputRequest> requests = [];
            state.Pending = [];

            StepOutcome[] outcomes = await Task.WhenAll(batch.Select(message =>
                    Task.Run(() => RunStepAsync(message, state, requests, options, cancellationToken), cancellationToken)))
                .ConfigureAwait(false);

            if (outcomes.FirstOrDefault(static outcome => outcome.Error is not null) is { } failed)
            {
                throw new StemWorkflowException(
                    $"Step '{failed.Message.TargetId}' of workflow '{Name}' failed: {failed.Error!.Message}",
                    failed.Message.TargetId,
                    checkpoint,
                    failed.Error);
            }

            foreach (StepOutcome outcome in outcomes)
            {
                if (outcome.Suspended)
                {
                    state.Pending.Add(outcome.Message);
                }
                else
                {
                    Route(outcome.Message.TargetId, outcome.Value, state);
                }
            }

            state.PendingRequests = requests;
            state.Superstep++;
            Raise(options, new StemWorkflowEvent(StemWorkflowEventKind.SuperstepCompleted, state.RunId, state.Superstep - 1));
            checkpoint = await SaveCheckpointAsync(state, options, cancellationToken).ConfigureAwait(false);

            if (requests.Count > 0)
            {
                return new StemWorkflowRunResult(
                    state.RunId,
                    StemWorkflowRunStatus.Suspended,
                    state.Outputs.ToArray(),
                    requests.ToArray(),
                    checkpoint);
            }
        }

        return new StemWorkflowRunResult(
            state.RunId,
            StemWorkflowRunStatus.Completed,
            state.Outputs.ToArray(),
            [],
            checkpoint);
    }

    private async Task<StepOutcome> RunStepAsync(
        WorkflowMessage message,
        WorkflowRunState state,
        List<StemWorkflowInputRequest> requests,
        StemWorkflowRunOptions options,
        CancellationToken cancellationToken)
    {
        StemExecutor executor = GetExecutor(message.TargetId);
        Raise(options, new StemWorkflowEvent(StemWorkflowEventKind.ExecutorStarted, state.RunId, state.Superstep, executor.Id, message.Value));
        try
        {
            object? value = await executor
                .ExecuteUntypedAsync(message.Value, new StemWorkflowContext(state, executor.Id, requests), cancellationToken)
                .ConfigureAwait(false);
            Raise(options, new StemWorkflowEvent(StemWorkflowEventKind.ExecutorCompleted, state.RunId, state.Superstep, executor.Id, value));
            return new StepOutcome(message, value, Suspended: false, Error: null);
        }
        catch (StemWorkflowSuspendedSignal)
        {
            Raise(options, new StemWorkflowEvent(StemWorkflowEventKind.ExecutorSuspended, state.RunId, state.Superstep, executor.Id));
            return new StepOutcome(message, null, Suspended: true, Error: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new StepOutcome(message, null, Suspended: false, exception);
        }
    }

    private void Route(string executorId, object? value, WorkflowRunState state)
    {
        IEnumerable<WorkflowEdge> outgoing = _edgesBySource[executorId];
        bool hasEdges = false;
        foreach (WorkflowEdge edge in outgoing)
        {
            hasEdges = true;
            if (!edge.IsFanIn)
            {
                if (edge.Condition?.Invoke(value) ?? true)
                {
                    state.Pending.Add(new WorkflowMessage(edge.Target, value));
                }

                continue;
            }

            if (!state.FanInBuffers.TryGetValue(edge.Index, out Dictionary<string, object?>? buffer))
            {
                buffer = new Dictionary<string, object?>(StringComparer.Ordinal);
                state.FanInBuffers[edge.Index] = buffer;
            }

            buffer[executorId] = value;
            if (edge.Sources.All(buffer.ContainsKey))
            {
                StemWorkflowOutput[] items = [.. edge.Sources.Select(source => new StemWorkflowOutput(source, buffer[source]))];
                state.FanInBuffers.Remove(edge.Index);
                state.Pending.Add(new WorkflowMessage(edge.Target, GetExecutor(edge.Target).CreateJoinInput(items)));
            }
        }

        if (!hasEdges)
        {
            state.Outputs.Add(new StemWorkflowOutput(executorId, value));
        }
    }

    private async ValueTask<StemWorkflowCheckpoint> SaveCheckpointAsync(
        WorkflowRunState state,
        StemWorkflowRunOptions options,
        CancellationToken cancellationToken)
    {
        StemWorkflowCheckpoint checkpoint = new(Name, state.RunId, state.Superstep, WorkflowCheckpointData.Capture(state));
        if (options.CheckpointStore is { } store)
        {
            await store.SaveAsync(state.RunId, checkpoint.CheckpointId, SerializeCheckpoint(checkpoint), cancellationToken)
                .ConfigureAwait(false);
            Raise(options, new StemWorkflowEvent(StemWorkflowEventKind.CheckpointSaved, state.RunId, state.Superstep, Value: checkpoint.CheckpointId));
        }

        return checkpoint;
    }

    private StemExecutor GetExecutor(string executorId)
    {
        return _executors.TryGetValue(executorId, out StemExecutor? executor)
            ? executor
            : throw new InvalidOperationException($"Workflow '{Name}' has no step '{executorId}'.");
    }

    private JsonTypeInfo GetTypeInfo(Type type)
    {
        try
        {
            return _jsonOptions.GetTypeInfo(type);
        }
        catch (NotSupportedException exception)
        {
            throw new NotSupportedException(
                $"Workflow '{Name}' cannot serialize {type.Name} in a checkpoint. " +
                "Pass JSON options whose resolver includes it to StemWorkflowBuilder.WithJsonOptions.",
                exception);
        }
    }

    private JsonElement ToElement(object? value, Type type)
    {
        return JsonSerializer.SerializeToElement(value, GetTypeInfo(type));
    }

    private object? FromElement(JsonElement element, Type type)
    {
        return element.Deserialize(GetTypeInfo(type));
    }

    private static void Raise(StemWorkflowRunOptions options, StemWorkflowEvent workflowEvent)
    {
        options.OnEvent?.Invoke(workflowEvent);
    }

    private sealed record StepOutcome(WorkflowMessage Message, object? Value, bool Suspended, Exception? Error);
}
