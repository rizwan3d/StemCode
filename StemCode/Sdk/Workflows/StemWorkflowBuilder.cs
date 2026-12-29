using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace StemCode.Sdk.Workflows;

/// <summary>
/// Builds a <see cref="StemWorkflow"/> graph. Use <see cref="AddExecutor"/> and
/// <see cref="AddParallel"/> for sequential and concurrent stages, or the edge
/// methods for arbitrary graphs with conditions, fan-out, fan-in, and loops.
/// Edge types are checked when the edge is added.
/// </summary>
public sealed class StemWorkflowBuilder
{
    private readonly Dictionary<string, StemExecutor> _executors = new(StringComparer.Ordinal);
    private readonly List<WorkflowEdge> _edges = [];
    private List<StemExecutor> _tails = [];
    private StemExecutor? _start;
    private JsonSerializerOptions? _jsonOptions;

    public StemWorkflowBuilder(string? name = null)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "workflow" : name.Trim();
    }

    public string Name { get; }

    /// <summary>
    /// Adds a sequential stage. The first stage is the start step. After a
    /// single step it adds an edge; after <see cref="AddParallel"/> it adds a
    /// fan-in, so the step receives all parallel outputs.
    /// </summary>
    public StemWorkflowBuilder AddExecutor(StemExecutor executor)
    {
        Register(executor);
        if (_tails.Count == 0)
        {
            _start ??= executor;
        }
        else if (_tails.Count == 1)
        {
            AddEdge(_tails[0], executor);
        }
        else
        {
            AddFanIn(_tails, executor);
        }

        _tails = [executor];
        return this;
    }

    /// <summary>
    /// Adds a concurrent stage: every step receives the previous stage's output
    /// and they run in the same superstep. Follow with <see cref="AddExecutor"/>
    /// to join their outputs.
    /// </summary>
    public StemWorkflowBuilder AddParallel(params StemExecutor[] executors)
    {
        ArgumentNullException.ThrowIfNull(executors);
        if (executors.Length == 0)
        {
            throw new ArgumentException("A parallel stage needs at least one step.", nameof(executors));
        }

        if (_tails.Count != 1)
        {
            throw new InvalidOperationException(
                _tails.Count == 0
                    ? "A parallel stage needs a preceding step. Add one with AddExecutor first."
                    : "A parallel stage cannot directly follow another parallel stage. Join it with AddExecutor first.");
        }

        AddFanOut(_tails[0], executors);
        _tails = [.. executors];
        return this;
    }

    /// <summary>Sets the step that receives the workflow input.</summary>
    public StemWorkflowBuilder SetStart(StemExecutor executor)
    {
        Register(executor);
        _start = executor;
        if (_tails.Count == 0)
        {
            _tails = [executor];
        }

        return this;
    }

    /// <summary>Sends every output of <paramref name="from"/> to <paramref name="to"/>.</summary>
    public StemWorkflowBuilder AddEdge(StemExecutor from, StemExecutor to)
    {
        return AddDirectEdge(from, to, condition: null);
    }

    /// <summary>
    /// Sends outputs of <paramref name="from"/> to <paramref name="to"/> only when
    /// <paramref name="condition"/> returns true. Use it for branches and loops.
    /// </summary>
    public StemWorkflowBuilder AddEdge<T>(StemExecutor from, StemExecutor to, Func<T, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return AddDirectEdge(from, to, value => value is T typed && condition(typed));
    }

    /// <summary>
    /// Conditional edge over untyped values, so the condition also sees null
    /// outputs. Used by the language bindings, whose steps exchange JSON.
    /// </summary>
    internal StemWorkflowBuilder AddConditionalEdge(StemExecutor from, StemExecutor to, Func<object?, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return AddDirectEdge(from, to, condition);
    }

    /// <summary>Sends every output of <paramref name="from"/> to each target; targets run concurrently.</summary>
    public StemWorkflowBuilder AddFanOut(StemExecutor from, params StemExecutor[] to)
    {
        ArgumentNullException.ThrowIfNull(to);
        foreach (StemExecutor target in to)
        {
            AddDirectEdge(from, target, condition: null);
        }

        return this;
    }

    /// <summary>
    /// Waits until every source has produced an output, then sends them together
    /// (in source order) to <paramref name="to"/>, which must be a text step or a
    /// <see cref="StemJoinExecutor{TItem, TOutput}"/>.
    /// </summary>
    public StemWorkflowBuilder AddFanIn(IReadOnlyList<StemExecutor> from, StemExecutor to)
    {
        ArgumentNullException.ThrowIfNull(from);
        if (from.Count < 2)
        {
            throw new ArgumentException("A fan-in needs at least two sources.", nameof(from));
        }

        Register(to);
        if (!to.CanJoin)
        {
            throw new InvalidOperationException(
                $"Step '{to.Id}' accepts {to.InputType.Name} and cannot receive a fan-in. " +
                "Use a text step or derive from StemJoinExecutor<TItem, TOutput>.");
        }

        foreach (StemExecutor source in from)
        {
            Register(source);
            if (!to.AcceptsJoinItem(source.OutputType))
            {
                throw new InvalidOperationException(
                    $"Fan-in step '{to.Id}' cannot accept {source.OutputType.Name} from '{source.Id}'.");
            }
        }

        if (from.Select(static source => source.Id).Distinct(StringComparer.Ordinal).Count() != from.Count)
        {
            throw new ArgumentException("Fan-in sources must be distinct.", nameof(from));
        }

        _edges.Add(new WorkflowEdge(_edges.Count, [.. from.Select(static source => source.Id)], to.Id, Condition: null, IsFanIn: true));
        return this;
    }

    /// <summary>
    /// JSON options whose type resolver covers your step input and output
    /// types, used to serialize checkpoints. Strings, numbers, booleans and
    /// string lists work without this.
    /// </summary>
    public StemWorkflowBuilder WithJsonOptions(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _jsonOptions = options;
        return this;
    }

    public StemWorkflow Build()
    {
        if (_start is null)
        {
            throw new InvalidOperationException("The workflow has no steps. Add one with AddExecutor or SetStart.");
        }

        JsonSerializerOptions jsonOptions = _jsonOptions is null
            ? new JsonSerializerOptions { TypeInfoResolver = StemWorkflowValueJsonContext.Default }
            : new JsonSerializerOptions(_jsonOptions)
            {
                TypeInfoResolver = JsonTypeInfoResolver.Combine(
                    _jsonOptions.TypeInfoResolver,
                    StemWorkflowValueJsonContext.Default)
            };
        jsonOptions.MakeReadOnly();

        return new StemWorkflow(
            Name,
            _start,
            new Dictionary<string, StemExecutor>(_executors, StringComparer.Ordinal),
            [.. _edges],
            jsonOptions);
    }

    private StemWorkflowBuilder AddDirectEdge(StemExecutor from, StemExecutor to, Func<object?, bool>? condition)
    {
        Register(from);
        Register(to);
        if (!to.InputType.IsAssignableFrom(from.OutputType))
        {
            throw new InvalidOperationException(
                $"Step '{from.Id}' produces {from.OutputType.Name} but '{to.Id}' accepts {to.InputType.Name}.");
        }

        _start ??= from;
        _edges.Add(new WorkflowEdge(_edges.Count, [from.Id], to.Id, condition, IsFanIn: false));
        return this;
    }

    private void Register(StemExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        if (_executors.TryGetValue(executor.Id, out StemExecutor? existing))
        {
            if (!ReferenceEquals(existing, executor))
            {
                throw new InvalidOperationException($"Another step already uses the id '{executor.Id}'.");
            }

            return;
        }

        _executors[executor.Id] = executor;
    }
}

internal sealed record WorkflowEdge(
    int Index,
    IReadOnlyList<string> Sources,
    string Target,
    Func<object?, bool>? Condition,
    bool IsFanIn);
