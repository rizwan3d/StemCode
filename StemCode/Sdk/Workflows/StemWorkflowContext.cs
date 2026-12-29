using System.Collections.Concurrent;

namespace StemCode.Sdk.Workflows;

/// <summary>What a step can see and do while it runs.</summary>
public sealed class StemWorkflowContext
{
    private readonly WorkflowRunState _state;
    private readonly List<StemWorkflowInputRequest> _requests;

    internal StemWorkflowContext(
        WorkflowRunState state,
        string executorId,
        List<StemWorkflowInputRequest> requests)
    {
        _state = state;
        ExecutorId = executorId;
        _requests = requests;
    }

    /// <summary>Id of the workflow run.</summary>
    public string RunId => _state.RunId;

    /// <summary>Id of the running step.</summary>
    public string ExecutorId { get; }

    /// <summary>Zero-based index of the current superstep.</summary>
    public int Superstep => _state.Superstep;

    /// <summary>
    /// String values shared by every step of the run. Safe to use from
    /// concurrent steps, and saved with checkpoints.
    /// </summary>
    public ConcurrentDictionary<string, string> SharedState => _state.SharedState;

    /// <summary>Answers supplied so far for <see cref="RequestInput"/>, by key. Used by the language bindings.</summary>
    internal IReadOnlyDictionary<string, string> Responses => _state.Responses;

    /// <summary>
    /// Returns the external answer for <paramref name="key"/>. When none has
    /// been supplied yet, the workflow suspends: the run returns
    /// <see cref="StemWorkflowRunStatus.Suspended"/> with this request, and
    /// this step runs again from the start once the run is resumed with an
    /// answer. Keys must be unique within a run.
    /// </summary>
    public string RequestInput(string key, string? prompt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (_state.Responses.TryGetValue(key, out string? response))
        {
            return response;
        }

        lock (_requests)
        {
            _requests.Add(new StemWorkflowInputRequest(key, ExecutorId, prompt));
        }

        throw new StemWorkflowSuspendedSignal();
    }
}

/// <summary>Unwinds a step that is waiting for external input. Never surfaces to callers.</summary>
internal sealed class StemWorkflowSuspendedSignal : Exception;
