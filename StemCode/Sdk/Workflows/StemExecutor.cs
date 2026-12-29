namespace StemCode.Sdk.Workflows;

/// <summary>
/// One step of a <see cref="StemWorkflow"/>. Derive from
/// <see cref="StemExecutor{TInput, TOutput}"/> (or <see cref="StemJoinExecutor{TItem, TOutput}"/>
/// for fan-in steps), or use the <see cref="Create{TInput, TOutput}"/> and
/// <see cref="FromAgent"/> factories.
/// </summary>
public abstract class StemExecutor
{
    private protected StemExecutor(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Id = id.Trim();
    }

    /// <summary>Unique id of the step within its workflow.</summary>
    public string Id { get; }

    /// <summary>The type of message this step accepts.</summary>
    public abstract Type InputType { get; }

    /// <summary>The type of value this step produces.</summary>
    public abstract Type OutputType { get; }

    /// <summary>True when this step can receive the combined outputs of a fan-in.</summary>
    internal abstract bool CanJoin { get; }

    /// <summary>Checks whether a fan-in source producing <paramref name="itemType"/> can feed this step.</summary>
    internal abstract bool AcceptsJoinItem(Type itemType);

    internal abstract object? CreateJoinInput(IReadOnlyList<StemWorkflowOutput> items);

    internal abstract ValueTask<object?> ExecuteUntypedAsync(
        object? input,
        StemWorkflowContext context,
        CancellationToken cancellationToken);

    /// <summary>Creates a step from a delegate.</summary>
    public static StemExecutor<TInput, TOutput> Create<TInput, TOutput>(
        string id,
        Func<TInput, StemWorkflowContext, CancellationToken, ValueTask<TOutput>> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return new DelegateExecutor<TInput, TOutput>(id, execute);
    }

    /// <summary>Creates a synchronous step from a delegate.</summary>
    public static StemExecutor<TInput, TOutput> Create<TInput, TOutput>(string id, Func<TInput, TOutput> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return new DelegateExecutor<TInput, TOutput>(id, (input, _, _) => ValueTask.FromResult(execute(input)));
    }

    /// <summary>Creates a fan-in step from a delegate that receives every source's output.</summary>
    public static StemJoinExecutor<TItem, TOutput> Join<TItem, TOutput>(
        string id,
        Func<IReadOnlyList<TItem>, StemWorkflowContext, CancellationToken, ValueTask<TOutput>> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        return new DelegateJoinExecutor<TItem, TOutput>(id, execute);
    }

    /// <summary>
    /// Wraps an agent as a text-in, text-out step. Each invocation runs on a
    /// fresh session. When fed by a fan-in, the sources' outputs are combined
    /// into one prompt with a heading per source step.
    /// </summary>
    public static StemAgentExecutor FromAgent(
        IStemAgent agent,
        string? id = null,
        Func<string, string>? promptTemplate = null,
        StemRunOptions? runOptions = null)
    {
        return new StemAgentExecutor(agent, id, promptTemplate, runOptions);
    }

    private sealed class DelegateExecutor<TInput, TOutput>(
        string id,
        Func<TInput, StemWorkflowContext, CancellationToken, ValueTask<TOutput>> execute)
        : StemExecutor<TInput, TOutput>(id)
    {
        protected override ValueTask<TOutput> ExecuteAsync(
            TInput input,
            StemWorkflowContext context,
            CancellationToken cancellationToken) => execute(input, context, cancellationToken);
    }

    private sealed class DelegateJoinExecutor<TItem, TOutput>(
        string id,
        Func<IReadOnlyList<TItem>, StemWorkflowContext, CancellationToken, ValueTask<TOutput>> execute)
        : StemJoinExecutor<TItem, TOutput>(id)
    {
        protected override ValueTask<TOutput> ExecuteAsync(
            IReadOnlyList<TItem> input,
            StemWorkflowContext context,
            CancellationToken cancellationToken) => execute(input, context, cancellationToken);
    }
}

/// <summary>A strongly typed workflow step.</summary>
public abstract class StemExecutor<TInput, TOutput> : StemExecutor
{
    protected StemExecutor(string id)
        : base(id)
    {
    }

    public sealed override Type InputType => typeof(TInput);

    public sealed override Type OutputType => typeof(TOutput);

    /// <summary>Text steps can join: source outputs are concatenated under per-source headings.</summary>
    internal override bool CanJoin => typeof(TInput) == typeof(string);

    internal override bool AcceptsJoinItem(Type itemType) => CanJoin;

    internal override object? CreateJoinInput(IReadOnlyList<StemWorkflowOutput> items)
    {
        if (!CanJoin)
        {
            throw new InvalidOperationException($"Step '{Id}' cannot receive a fan-in.");
        }

        return string.Join(
            "\n\n",
            items.Select(static item => $"## {item.ExecutorId}\n{item.Value}"));
    }

    /// <summary>Runs the step for one input message.</summary>
    protected abstract ValueTask<TOutput> ExecuteAsync(
        TInput input,
        StemWorkflowContext context,
        CancellationToken cancellationToken);

    internal sealed override async ValueTask<object?> ExecuteUntypedAsync(
        object? input,
        StemWorkflowContext context,
        CancellationToken cancellationToken)
    {
        if (input is not TInput typed)
        {
            if (input is null && default(TInput) is null)
            {
                typed = default!;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Step '{Id}' expects {typeof(TInput).Name} but received {input?.GetType().Name ?? "null"}.");
            }
        }

        return await ExecuteAsync(typed, context, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>A fan-in step that receives the outputs of all its sources, in source order.</summary>
public abstract class StemJoinExecutor<TItem, TOutput> : StemExecutor<IReadOnlyList<TItem>, TOutput>
{
    protected StemJoinExecutor(string id)
        : base(id)
    {
    }

    internal override bool CanJoin => true;

    internal override bool AcceptsJoinItem(Type itemType) => typeof(TItem).IsAssignableFrom(itemType);

    internal override object? CreateJoinInput(IReadOnlyList<StemWorkflowOutput> items)
    {
        return items.Select(static item => (TItem)item.Value!).ToArray();
    }
}

/// <summary>Runs an <see cref="IStemAgent"/> as a text-in, text-out workflow step.</summary>
public sealed class StemAgentExecutor : StemExecutor<string, string>
{
    private readonly IStemAgent _agent;
    private readonly Func<string, string>? _promptTemplate;
    private readonly StemRunOptions? _runOptions;

    internal StemAgentExecutor(
        IStemAgent agent,
        string? id,
        Func<string, string>? promptTemplate,
        StemRunOptions? runOptions)
        : base(string.IsNullOrWhiteSpace(id) ? (agent ?? throw new ArgumentNullException(nameof(agent))).Name : id)
    {
        _agent = agent;
        _promptTemplate = promptTemplate;
        _runOptions = runOptions;
    }

    public IStemAgent Agent => _agent;

    protected override async ValueTask<string> ExecuteAsync(
        string input,
        StemWorkflowContext context,
        CancellationToken cancellationToken)
    {
        string prompt = _promptTemplate is null ? input : _promptTemplate(input);
        StemResponse response = await _agent
            .RunAsync(new StemRequest(prompt) { Options = _runOptions }, session: null, cancellationToken)
            .ConfigureAwait(false);
        return response.Text;
    }
}
