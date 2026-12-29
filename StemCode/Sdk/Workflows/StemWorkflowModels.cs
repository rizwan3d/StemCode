using System.Collections.Concurrent;

namespace StemCode.Sdk.Workflows;

public enum StemWorkflowRunStatus
{
    /// <summary>No messages are left to process.</summary>
    Completed,

    /// <summary>One or more steps are waiting for external input; resume with answers.</summary>
    Suspended
}

/// <summary>A value produced by a step.</summary>
public sealed record StemWorkflowOutput(string ExecutorId, object? Value);

/// <summary>A request for external input raised by <see cref="StemWorkflowContext.RequestInput"/>.</summary>
public sealed record StemWorkflowInputRequest(string Key, string ExecutorId, string? Prompt);

public enum StemWorkflowEventKind
{
    ExecutorStarted,
    ExecutorCompleted,
    ExecutorSuspended,
    SuperstepCompleted,
    CheckpointSaved
}

/// <summary>Progress notification raised while a workflow runs.</summary>
public sealed record StemWorkflowEvent(
    StemWorkflowEventKind Kind,
    string RunId,
    int Superstep,
    string? ExecutorId = null,
    object? Value = null);

/// <summary>Options for one workflow run or resume.</summary>
public sealed record StemWorkflowRunOptions
{
    /// <summary>Saves a checkpoint after every superstep. Null keeps checkpoints in memory only.</summary>
    public IStemWorkflowCheckpointStore? CheckpointStore { get; init; }

    /// <summary>Stops runaway loops. Default 100.</summary>
    public int MaxSupersteps { get; init; } = 100;

    /// <summary>Receives progress events. Called from worker threads.</summary>
    public Action<StemWorkflowEvent>? OnEvent { get; init; }

    /// <summary>Id for a new run. Defaults to a new GUID.</summary>
    public string? RunId { get; init; }
}

/// <summary>Outcome of a workflow run or resume.</summary>
public sealed class StemWorkflowRunResult
{
    internal StemWorkflowRunResult(
        string runId,
        StemWorkflowRunStatus status,
        IReadOnlyList<StemWorkflowOutput> outputs,
        IReadOnlyList<StemWorkflowInputRequest> pendingRequests,
        StemWorkflowCheckpoint checkpoint)
    {
        RunId = runId;
        Status = status;
        Outputs = outputs;
        PendingRequests = pendingRequests;
        Checkpoint = checkpoint;
    }

    public string RunId { get; }

    public StemWorkflowRunStatus Status { get; }

    /// <summary>Values produced by steps with no outgoing edges, in the order they finished.</summary>
    public IReadOnlyList<StemWorkflowOutput> Outputs { get; }

    /// <summary>External input the run is waiting for when suspended.</summary>
    public IReadOnlyList<StemWorkflowInputRequest> PendingRequests { get; }

    /// <summary>The latest checkpoint; pass it to <see cref="StemWorkflow.ResumeAsync"/>.</summary>
    public StemWorkflowCheckpoint Checkpoint { get; }

    /// <summary>The last output, cast to <typeparamref name="T"/>.</summary>
    public T GetOutput<T>()
    {
        if (Outputs.Count == 0)
        {
            throw new InvalidOperationException(
                Status == StemWorkflowRunStatus.Suspended
                    ? "The workflow is suspended and has not produced an output yet."
                    : "The workflow produced no output.");
        }

        return (T)Outputs[^1].Value!;
    }
}

/// <summary>Thrown when a step fails. The checkpoint lets you retry from the failed superstep.</summary>
public sealed class StemWorkflowException(
    string message,
    string executorId,
    StemWorkflowCheckpoint checkpoint,
    Exception innerException) : Exception(message, innerException)
{
    public string ExecutorId { get; } = executorId;

    public StemWorkflowCheckpoint Checkpoint { get; } = checkpoint;
}

/// <summary>Live, mutable state of a run. Captured into checkpoints between supersteps.</summary>
internal sealed class WorkflowRunState
{
    public required string RunId { get; init; }

    public int Superstep { get; set; }

    public List<WorkflowMessage> Pending { get; set; } = [];

    /// <summary>Fan-in edge index → source executor id → output.</summary>
    public Dictionary<int, Dictionary<string, object?>> FanInBuffers { get; } = [];

    public List<StemWorkflowOutput> Outputs { get; } = [];

    public ConcurrentDictionary<string, string> SharedState { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Responses { get; } = new(StringComparer.Ordinal);

    public List<StemWorkflowInputRequest> PendingRequests { get; set; } = [];
}

internal sealed record WorkflowMessage(string TargetId, object? Value);
