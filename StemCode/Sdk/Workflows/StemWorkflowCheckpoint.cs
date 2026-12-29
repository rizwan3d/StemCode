using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StemCode.Sdk.Workflows;

/// <summary>
/// A resumable snapshot of a workflow run, taken between supersteps. Use
/// <see cref="StemWorkflow.SerializeCheckpoint"/> and
/// <see cref="StemWorkflow.DeserializeCheckpoint"/> to persist it.
/// </summary>
public sealed class StemWorkflowCheckpoint
{
    internal StemWorkflowCheckpoint(
        string workflowName,
        string runId,
        int superstep,
        WorkflowCheckpointData data)
    {
        CheckpointId = Guid.NewGuid().ToString("N");
        WorkflowName = workflowName;
        RunId = runId;
        Superstep = superstep;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        Data = data;
    }

    internal StemWorkflowCheckpoint(WorkflowCheckpointDocument document, WorkflowCheckpointData data)
    {
        CheckpointId = document.CheckpointId;
        WorkflowName = document.WorkflowName;
        RunId = document.RunId;
        Superstep = document.Superstep;
        CreatedAtUtc = document.CreatedAtUtc;
        Data = data;
    }

    public string CheckpointId { get; }

    public string WorkflowName { get; }

    public string RunId { get; }

    /// <summary>The superstep that runs next when resumed.</summary>
    public int Superstep { get; }

    /// <summary>True when the run was waiting for external input at this checkpoint.</summary>
    public bool IsSuspended => Data.PendingRequests.Count > 0;

    public DateTimeOffset CreatedAtUtc { get; }

    internal WorkflowCheckpointData Data { get; }
}

/// <summary>Live values of a checkpoint (not yet serialized).</summary>
internal sealed record WorkflowCheckpointData(
    IReadOnlyList<WorkflowMessage> Pending,
    IReadOnlyDictionary<int, Dictionary<string, object?>> FanInBuffers,
    IReadOnlyList<StemWorkflowOutput> Outputs,
    IReadOnlyDictionary<string, string> SharedState,
    IReadOnlyDictionary<string, string> Responses,
    IReadOnlyList<StemWorkflowInputRequest> PendingRequests)
{
    public static WorkflowCheckpointData Capture(WorkflowRunState state)
    {
        return new WorkflowCheckpointData(
            state.Pending.ToArray(),
            state.FanInBuffers.ToDictionary(
                static pair => pair.Key,
                static pair => new Dictionary<string, object?>(pair.Value, StringComparer.Ordinal)),
            state.Outputs.ToArray(),
            new Dictionary<string, string>(state.SharedState, StringComparer.Ordinal),
            new Dictionary<string, string>(state.Responses, StringComparer.Ordinal),
            state.PendingRequests.ToArray());
    }

    public WorkflowRunState Restore(string runId, int superstep)
    {
        WorkflowRunState state = new()
        {
            RunId = runId,
            Superstep = superstep,
            Pending = [.. Pending],
            PendingRequests = [.. PendingRequests]
        };
        foreach ((int edge, Dictionary<string, object?> buffer) in FanInBuffers)
        {
            state.FanInBuffers[edge] = new Dictionary<string, object?>(buffer, StringComparer.Ordinal);
        }

        state.Outputs.AddRange(Outputs);
        foreach ((string key, string value) in SharedState)
        {
            state.SharedState[key] = value;
        }

        foreach ((string key, string value) in Responses)
        {
            state.Responses[key] = value;
        }

        return state;
    }
}

/// <summary>Storage adapter for workflow checkpoints, as serialized JSON.</summary>
public interface IStemWorkflowCheckpointStore
{
    ValueTask SaveAsync(string runId, string checkpointId, string serializedCheckpoint, CancellationToken cancellationToken = default);

    /// <summary>Returns the checkpoint, or null when it does not exist.</summary>
    ValueTask<string?> LoadAsync(string runId, string checkpointId, CancellationToken cancellationToken = default);

    /// <summary>Checkpoint ids of a run, oldest first.</summary>
    ValueTask<IReadOnlyList<string>> ListAsync(string runId, CancellationToken cancellationToken = default);
}

/// <summary>Process-local checkpoint store.</summary>
public sealed class InMemoryStemWorkflowCheckpointStore : IStemWorkflowCheckpointStore
{
    private readonly ConcurrentDictionary<string, List<(string Id, string Json)>> _runs = new(StringComparer.Ordinal);

    public ValueTask SaveAsync(string runId, string checkpointId, string serializedCheckpoint, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serializedCheckpoint);
        List<(string Id, string Json)> checkpoints = _runs.GetOrAdd(runId, static _ => []);
        lock (checkpoints)
        {
            checkpoints.Add((checkpointId, serializedCheckpoint));
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<string?> LoadAsync(string runId, string checkpointId, CancellationToken cancellationToken = default)
    {
        if (!_runs.TryGetValue(runId, out List<(string Id, string Json)>? checkpoints))
        {
            return ValueTask.FromResult<string?>(null);
        }

        lock (checkpoints)
        {
            return ValueTask.FromResult<string?>(
                checkpoints.LastOrDefault(item => item.Id == checkpointId).Json);
        }
    }

    public ValueTask<IReadOnlyList<string>> ListAsync(string runId, CancellationToken cancellationToken = default)
    {
        if (!_runs.TryGetValue(runId, out List<(string Id, string Json)>? checkpoints))
        {
            return ValueTask.FromResult<IReadOnlyList<string>>([]);
        }

        lock (checkpoints)
        {
            return ValueTask.FromResult<IReadOnlyList<string>>(checkpoints.Select(static item => item.Id).ToArray());
        }
    }
}

internal sealed record WorkflowCheckpointDocument(
    int Version,
    string CheckpointId,
    string WorkflowName,
    string RunId,
    int Superstep,
    DateTimeOffset CreatedAtUtc,
    List<WorkflowMessageDocument> Pending,
    List<WorkflowFanInDocument> FanIns,
    List<WorkflowOutputDocument> Outputs,
    Dictionary<string, string> SharedState,
    Dictionary<string, string> Responses,
    List<StemWorkflowInputRequest> PendingRequests);

internal sealed record WorkflowMessageDocument(string TargetId, JsonElement Value);

internal sealed record WorkflowFanInDocument(int Edge, List<WorkflowOutputDocument> Received);

internal sealed record WorkflowOutputDocument(string ExecutorId, JsonElement Value);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(WorkflowCheckpointDocument))]
internal sealed partial class StemWorkflowCheckpointJsonContext : JsonSerializerContext;

/// <summary>Default value types checkpoints can serialize without extra configuration.</summary>
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
internal sealed partial class StemWorkflowValueJsonContext : JsonSerializerContext;
