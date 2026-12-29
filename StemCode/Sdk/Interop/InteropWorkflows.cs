using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using StemCode.Sdk.Workflows;

namespace StemCode.Sdk.Interop;

/// <summary>
/// Workflow steps from the language bindings exchange JSON values, so every
/// binding step has the input and output type <see cref="JsonNode"/>.
/// </summary>
internal static class InteropWorkflowSteps
{
    public static async ValueTask<JsonNode?> RunAsync(
        string callbackId,
        string kind,
        JsonNode? input,
        StemWorkflowContext context)
    {
        while (true)
        {
            Dictionary<string, string> before = new(context.SharedState, StringComparer.Ordinal);
            JsonNode? result = await InteropRuntime.CallAsync(callbackId, kind, new JsonObject
            {
                ["input"] = input?.DeepClone(),
                ["context"] = new JsonObject
                {
                    ["runId"] = context.RunId,
                    ["executorId"] = context.ExecutorId,
                    ["superstep"] = context.Superstep,
                    ["sharedState"] = InteropJson.StringMap(before),
                    ["responses"] = InteropJson.StringMap(context.Responses)
                }
            }).ConfigureAwait(false);

            if (InteropJson.Obj(result, "sharedState") is { } shared)
            {
                Dictionary<string, string> after = InteropJson.ReadStringMap(shared);
                foreach (string removed in before.Keys.Where(key => !after.ContainsKey(key)))
                {
                    context.SharedState.TryRemove(removed, out _);
                }

                foreach ((string key, string value) in after)
                {
                    context.SharedState[key] = value;
                }
            }

            if (InteropJson.Obj(result, "suspend") is { } suspend)
            {
                // Throws the suspension signal unless an answer arrived meanwhile; then run again.
                context.RequestInput(InteropJson.RequiredStr(suspend, "key"), InteropJson.Str(suspend, "prompt"));
                continue;
            }

            return result is JsonObject obj ? InteropJson.Detach(obj, "output") : null;
        }
    }

    public static JsonObject ExecutorJson(StemExecutor executor, string kind)
    {
        return new JsonObject
        {
            ["handle"] = InteropRuntime.Register(executor),
            ["id"] = executor.Id,
            ["kind"] = kind
        };
    }

    public static JsonObject CheckpointJson(StemWorkflowCheckpoint checkpoint)
    {
        return new JsonObject
        {
            ["handle"] = InteropRuntime.Register(checkpoint),
            ["checkpointId"] = checkpoint.CheckpointId,
            ["workflowName"] = checkpoint.WorkflowName,
            ["runId"] = checkpoint.RunId,
            ["superstep"] = checkpoint.Superstep,
            ["isSuspended"] = checkpoint.IsSuspended,
            ["createdAtUtc"] = checkpoint.CreatedAtUtc.ToString("O")
        };
    }

    public static JsonObject RunResultJson(StemWorkflowRunResult result)
    {
        return new JsonObject
        {
            ["runId"] = result.RunId,
            ["status"] = InteropJson.EnumName(result.Status),
            ["outputs"] = InteropJson.Array(result.Outputs.Select(static output => (JsonNode?)new JsonObject
            {
                ["executorId"] = output.ExecutorId,
                ["value"] = InteropJson.ToNode(output.Value)
            })),
            ["pendingRequests"] = InteropJson.Array(result.PendingRequests.Select(static request => (JsonNode?)new JsonObject
            {
                ["key"] = request.Key,
                ["executorId"] = request.ExecutorId,
                ["prompt"] = request.Prompt
            })),
            ["checkpoint"] = CheckpointJson(result.Checkpoint)
        };
    }

    public static StemWorkflowRunOptions RunOptions(JsonNode? options, List<InteropEventSink> sinks)
    {
        StemWorkflowRunOptions runOptions = new()
        {
            CheckpointStore = InteropRuntime.ResolveOptional<IStemWorkflowCheckpointStore>(options, "checkpointStore"),
            MaxSupersteps = InteropJson.Int(options, "maxSupersteps") ?? 100,
            RunId = InteropJson.Str(options, "runId")
        };

        if (InteropJson.Str(options, "eventCallback") is { } callback)
        {
            InteropEventSink sink = new(callback);
            sinks.Add(sink);
            runOptions = runOptions with
            {
                OnEvent = workflowEvent => sink.Emit("workflowEvent", new JsonObject
                {
                    ["kind"] = InteropJson.EnumName(workflowEvent.Kind),
                    ["runId"] = workflowEvent.RunId,
                    ["superstep"] = workflowEvent.Superstep,
                    ["executorId"] = workflowEvent.ExecutorId,
                    ["value"] = InteropJson.ToNode(workflowEvent.Value)
                })
            };
        }

        return runOptions;
    }

    public static JsonSerializerOptions JsonOptions { get; } = new() { TypeInfoResolver = InteropWorkflowJsonContext.Default };
}

/// <summary>A step implemented in the host language.</summary>
internal sealed class InteropFunctionExecutor(string id, string callbackId) : StemExecutor<JsonNode?, JsonNode?>(id)
{
    protected override ValueTask<JsonNode?> ExecuteAsync(JsonNode? input, StemWorkflowContext context, CancellationToken cancellationToken)
    {
        return InteropWorkflowSteps.RunAsync(callbackId, "step", input, context);
    }
}

/// <summary>A fan-in step implemented in the host language; it receives every source's output as an array.</summary>
internal sealed class InteropJoinExecutor(string id, string callbackId) : StemJoinExecutor<JsonNode?, JsonNode?>(id)
{
    protected override ValueTask<JsonNode?> ExecuteAsync(
        IReadOnlyList<JsonNode?> input,
        StemWorkflowContext context,
        CancellationToken cancellationToken)
    {
        JsonArray items = InteropJson.Array(input.Select(static item => item?.DeepClone()));
        return InteropWorkflowSteps.RunAsync(callbackId, "join", items, context);
    }
}

/// <summary>
/// Runs an agent as a JSON step: text values become the prompt as is, other
/// values as JSON text, and the answer is a text value. Like
/// <see cref="StemAgentExecutor"/> it can receive a fan-in, which combines the
/// sources under per-source headings.
/// </summary>
internal sealed class InteropAgentExecutor(
    IStemAgent agent,
    string? id,
    string? promptTemplateCallback,
    StemRunOptions? runOptions)
    : StemExecutor<JsonNode?, JsonNode?>(string.IsNullOrWhiteSpace(id) ? agent.Name : id)
{
    internal override bool CanJoin => true;

    internal override bool AcceptsJoinItem(Type itemType) => true;

    internal override object? CreateJoinInput(IReadOnlyList<StemWorkflowOutput> items)
    {
        return JsonValue.Create(string.Join(
            "\n\n",
            items.Select(static item => $"## {item.ExecutorId}\n{Text(item.Value as JsonNode)}")));
    }

    protected override async ValueTask<JsonNode?> ExecuteAsync(JsonNode? input, StemWorkflowContext context, CancellationToken cancellationToken)
    {
        string prompt = Text(input);
        if (promptTemplateCallback is not null)
        {
            JsonNode? templated = await InteropRuntime.CallAsync(promptTemplateCallback, "promptTemplate", new JsonObject
            {
                ["input"] = prompt
            }).ConfigureAwait(false);
            prompt = Text(templated);
        }

        StemResponse response = await agent
            .RunAsync(new StemRequest(prompt) { Options = runOptions }, session: null, cancellationToken)
            .ConfigureAwait(false);
        return JsonValue.Create(response.Text);
    }

    private static string Text(JsonNode? value)
    {
        return value switch
        {
            null => string.Empty,
            JsonValue text when text.GetValueKind() == JsonValueKind.String => text.GetValue<string>(),
            _ => value.ToJsonString()
        };
    }
}

/// <summary>A workflow checkpoint store implemented in the host language.</summary>
internal sealed class InteropCheckpointStore(string callbackId) : IStemWorkflowCheckpointStore
{
    public async ValueTask SaveAsync(string runId, string checkpointId, string serializedCheckpoint, CancellationToken cancellationToken = default)
    {
        await InteropRuntime.CallAsync(callbackId, "save", new JsonObject
        {
            ["runId"] = runId,
            ["checkpointId"] = checkpointId,
            ["serializedCheckpoint"] = serializedCheckpoint
        }).ConfigureAwait(false);
    }

    public async ValueTask<string?> LoadAsync(string runId, string checkpointId, CancellationToken cancellationToken = default)
    {
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "load", new JsonObject
        {
            ["runId"] = runId,
            ["checkpointId"] = checkpointId
        }).ConfigureAwait(false);
        return result is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
    }

    public async ValueTask<IReadOnlyList<string>> ListAsync(string runId, CancellationToken cancellationToken = default)
    {
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "list", new JsonObject { ["runId"] = runId })
            .ConfigureAwait(false);
        return result is JsonArray array
            ? [.. array.Select(static item => item?.GetValue<string>()).Where(static item => item is not null).Select(static item => item!)]
            : [];
    }
}

[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(IReadOnlyList<JsonNode>))]
internal sealed partial class InteropWorkflowJsonContext : JsonSerializerContext;
