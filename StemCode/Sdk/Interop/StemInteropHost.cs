using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Sdk.Workflows;

namespace StemCode.Sdk.Interop;

/// <summary>
/// Language-neutral entry point used by the Python and JavaScript/TypeScript
/// SDKs. Every call takes a JSON request <c>{ "op": ..., "args": { ... } }</c>
/// and returns <c>{ "ok": true, "result": ... }</c> or
/// <c>{ "ok": false, "error": { "type", "message", "details" } }</c>.
/// .NET objects are referred to by handle ids; code that runs in the host
/// language (tools, middleware, workflow steps, custom agents, stores) is
/// reached through the dispatcher registered with <see cref="SetDispatcher"/>.
/// </summary>
public static class StemInteropHost
{
    /// <summary>Version of the request protocol. Bindings check it on load.</summary>
    public const int ProtocolVersion = 1;

    private static readonly ConcurrentDictionary<string, CancellationTokenSource> Cancellations = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers the function that delivers callbacks to the host language. It
    /// receives <c>{ "callback", "kind", "args" }</c> and returns the same envelope
    /// shape as <see cref="InvokeAsync"/>.
    /// </summary>
    public static void SetDispatcher(Func<string, Task<string>> dispatcher)
    {
        InteropRuntime.SetDispatcher(dispatcher);
    }

    /// <summary>Runs one request. Never throws: failures are returned in the envelope.</summary>
    public static Task<string> InvokeAsync(string requestJson)
    {
        return Task.Run(() => InvokeCoreAsync(requestJson));
    }

    private static async Task<string> InvokeCoreAsync(string requestJson)
    {
        try
        {
            JsonObject request = JsonNode.Parse(requestJson) as JsonObject
                ?? throw new ArgumentException("The request must be a JSON object.");
            string op = InteropJson.RequiredStr(request, "op");
            JsonObject args = InteropJson.Obj(request, "args") ?? [];
            JsonNode? result = await DispatchAsync(op, args).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["result"] = result }.ToJsonString();
        }
        catch (Exception exception)
        {
            return new JsonObject { ["ok"] = false, ["error"] = Error(exception) }.ToJsonString();
        }
    }

    private static async Task<JsonNode?> DispatchAsync(string op, JsonObject args)
    {
        switch (op)
        {
            // --- Runtime ----------------------------------------------------
            case "info":
                return new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["version"] = typeof(StemInteropHost).Assembly.GetName().Version?.ToString(),
                    ["activitySourceName"] = StemCodeObservability.ActivitySourceName,
                    ["buildProfileName"] = StemCodeBuildTools.ProfileName,
                    ["buildTools"] = InteropJson.Array(StemCodeBuildTools.All),
                    ["reasoningEfforts"] = InteropJson.Array(Enum.GetValues<ReasoningEffort>().Select(InteropModels.ReasoningEffortName))
                };
            case "release":
                foreach (string handle in InteropJson.Strings(args, "handles"))
                {
                    if (InteropRuntime.Release(handle) is CancellationTokenSource cts)
                    {
                        cts.Dispose();
                    }
                }

                return null;
            case "next":
                return await InteropRuntime.RunContinuationAsync(
                    InteropJson.RequiredStr(args, "token"),
                    InteropJson.Obj(args, "args") ?? []).ConfigureAwait(false);
            case "cancel.create":
                return InteropRuntime.Register(new CancellationTokenSource());
            case "cancel.trigger":
                await InteropRuntime.Resolve<CancellationTokenSource>(args, "token").CancelAsync().ConfigureAwait(false);
                return null;

            // --- Discovery --------------------------------------------------
            case "profiles.list":
                return InteropJson.Array(StemCodeAgentProfiles.List(InteropJson.Str(args, "workspaceRoot"))
                    .Select(static profile => (JsonNode?)new JsonObject
                    {
                        ["name"] = profile.Name,
                        ["description"] = profile.Description,
                        ["isSubagent"] = profile.IsSubagent
                    }));
            case "models.list":
                {
                    using HttpClient httpClient = new();
                    IReadOnlyList<AvailableModel> models = await new StemCodeModelCatalog(httpClient)
                        .GetAvailableModelsAsync(
                            InteropAgents.ProviderProfile(args),
                            InteropJson.RequiredStr(args, "apiKey"),
                            Token(args))
                        .ConfigureAwait(false);
                    return InteropJson.Array(models.Select(static model => (JsonNode?)new JsonObject
                    {
                        ["id"] = model.Id,
                        ["contextWindowTokens"] = model.ContextWindowTokens
                    }));
                }

            // --- Client -----------------------------------------------------
            case "client.create":
                {
                    List<IDisposable> resources = [];
                    StemCodeClient client = InteropAgents.Replay(InteropJson.Obj(args, "spec"), resources).Build();
                    InteropEventSink? events = InteropJson.Str(args, "eventCallback") is { } callback ? new InteropEventSink(callback) : null;
                    if (events is not null)
                    {
                        InteropAgents.AttachEvents(client, events, sessionId: null);
                    }

                    return InteropRuntime.Register(new InteropClientEntry(client, events, resources));
                }
            case "client.initialize":
                {
                    InteropClientEntry entry = InteropRuntime.Resolve<InteropClientEntry>(args, "client");
                    StemCodeSession session = await entry.Client.InitializeAsync(Token(args)).ConfigureAwait(false);
                    await InteropEventSink.FlushAsync(entry.Events).ConfigureAwait(false);
                    return InteropModels.Session(session);
                }
            case "client.runTurn":
                {
                    InteropClientEntry entry = InteropRuntime.Resolve<InteropClientEntry>(args, "client");
                    ConversationTurnResult result = await entry.Client
                        .RunTurnAsync(InteropJson.RequiredStr(args, "prompt"), InteropModels.Attachments(args), Token(args))
                        .ConfigureAwait(false);
                    await InteropEventSink.FlushAsync(entry.Events).ConfigureAwait(false);
                    return InteropModels.TurnResult(result);
                }
            case "client.runCommand":
                {
                    InteropClientEntry entry = InteropRuntime.Resolve<InteropClientEntry>(args, "client");
                    JsonObject result = InteropModels.CommandResult(await entry.Client
                        .RunCommandAsync(InteropJson.RequiredStr(args, "commandText"), Token(args))
                        .ConfigureAwait(false));
                    await InteropEventSink.FlushAsync(entry.Events).ConfigureAwait(false);
                    return result;
                }
            case "client.dispose":
                {
                    string handle = InteropJson.RequiredStr(args, "client");
                    if (InteropRuntime.Release(handle) is InteropClientEntry entry)
                    {
                        await entry.DisposeAsync().ConfigureAwait(false);
                    }

                    return null;
                }

            // --- Agents -----------------------------------------------------
            case "agent.build":
                {
                    List<IDisposable> resources = [];
                    StemCodeAgent agent = InteropAgents.Replay(InteropJson.Obj(args, "spec"), resources)
                        .BuildAgent(InteropJson.Str(args, "name"), InteropJson.Str(args, "id"), InteropJson.Str(args, "description"));
                    InteropEventSink? events = InteropJson.Str(args, "eventCallback") is { } callback ? new InteropEventSink(callback) : null;
                    if (events is not null)
                    {
                        agent.ClientCreated += (_, e) => InteropAgents.AttachEvents(e.Client, events, e.Session.Id);
                    }

                    return InteropAgents.AgentJson(new InteropAgentEntry(agent, events, resources));
                }
            case "agent.custom":
                return InteropAgents.AgentJson(new InteropAgentEntry(
                    new InteropScriptAgent(
                        InteropJson.RequiredStr(args, "callback"),
                        InteropJson.Str(args, "name"),
                        InteropJson.Str(args, "id"),
                        InteropJson.Str(args, "description")),
                    events: null,
                    resources: []));
            case "agent.wrap":
                {
                    InteropAgentEntry inner = InteropRuntime.Resolve<InteropAgentEntry>(args, "agent");
                    StemAgentBuilder builder = inner.Agent.AsBuilder();
                    foreach (JsonNode? call in InteropJson.Arr(args, "calls") ?? [])
                    {
                        string callback = InteropJson.RequiredStr(call, "callback");
                        _ = InteropJson.RequiredStr(call, "m") switch
                        {
                            "UseAgentMiddleware" => builder.UseAgentMiddleware(InteropMiddleware.Agent(callback)),
                            "UseResponseMiddleware" => builder.UseResponseMiddleware(InteropMiddleware.Response(callback)),
                            string other => throw new ArgumentException($"Unsupported agent builder method '{other}'.")
                        };
                    }

                    return InteropAgents.AgentJson(new InteropAgentEntry(builder.Build(), inner.Events, []));
                }
            case "agent.createSession":
                return InteropAgents.SessionJson(await InteropAgents.ResolveAgent(args)
                    .CreateSessionAsync(Token(args)).ConfigureAwait(false));
            case "agent.run":
                {
                    InteropAgentEntry entry = InteropRuntime.Resolve<InteropAgentEntry>(args, "agent");
                    InteropEventSink? stream = InteropJson.Str(args, "streamCallback") is { } callback ? new InteropEventSink(callback) : null;
                    StemRequest request = InteropModels.RequestFromJson(
                        args["request"],
                        baseline: null,
                        onAssistantText: stream is null ? null : text => stream.Emit("text", new JsonObject { ["text"] = text }));
                    StemSession? session = InteropRuntime.ResolveOptional<StemSession>(args, "session");
                    StemResponse response = await entry.Agent.RunAsync(request, session, Token(args)).ConfigureAwait(false);
                    await InteropEventSink.FlushAsync(stream).ConfigureAwait(false);
                    await InteropEventSink.FlushAsync(entry.Events).ConfigureAwait(false);
                    return InteropModels.Response(response);
                }
            case "agent.serializeSession":
                return await InteropAgents.ResolveAgent(args)
                    .SerializeSessionAsync(InteropRuntime.Resolve<StemSession>(args, "session"), Token(args))
                    .ConfigureAwait(false);
            case "agent.deserializeSession":
                return InteropAgents.SessionJson(await InteropAgents.ResolveAgent(args)
                    .DeserializeSessionAsync(InteropJson.RequiredStr(args, "serializedSession"), Token(args))
                    .ConfigureAwait(false));
            case "agent.cloneSession":
                return InteropAgents.SessionJson(await InteropAgents.ResolveAgent(args)
                    .CloneSessionAsync(InteropRuntime.Resolve<StemSession>(args, "session"), Token(args))
                    .ConfigureAwait(false));
            case "agent.saveSession":
                await InteropAgents.ResolveAgent(args)
                    .SaveSessionAsync(
                        InteropRuntime.Resolve<StemSession>(args, "session"),
                        InteropRuntime.Resolve<IStemSessionStore>(args, "store"),
                        Token(args))
                    .ConfigureAwait(false);
                return null;
            case "agent.loadSession":
                return InteropAgents.SessionJsonOrNull(await InteropAgents.ResolveAgent(args)
                    .LoadSessionAsync(
                        InteropJson.RequiredStr(args, "sessionId"),
                        InteropRuntime.Resolve<IStemSessionStore>(args, "store"),
                        Token(args))
                    .ConfigureAwait(false));

            // --- Sessions ---------------------------------------------------
            case "session.get":
                return InteropAgents.SessionJson(InteropRuntime.Resolve<StemSession>(args, "session"));
            case "session.setMetadata":
                {
                    StemSession session = InteropRuntime.Resolve<StemSession>(args, "session");
                    string key = InteropJson.RequiredStr(args, "key");
                    if (InteropJson.Str(args, "value") is { } value)
                    {
                        session.Metadata[key] = value;
                    }
                    else
                    {
                        session.Metadata.Remove(key);
                    }

                    return InteropAgents.SessionJson(session);
                }
            case "session.dispose":
                {
                    if (InteropRuntime.Release(InteropJson.RequiredStr(args, "session")) is StemSession session)
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                    }

                    return null;
                }

            // --- Session stores ---------------------------------------------
            case "sessionStore.create":
                return InteropRuntime.Register(InteropJson.RequiredStr(args, "kind") switch
                {
                    "memory" => new InMemoryStemSessionStore(),
                    "file" => new FileStemSessionStore(InteropJson.RequiredStr(args, "directory")),
                    "custom" => (IStemSessionStore)new InteropSessionStore(InteropJson.RequiredStr(args, "callback")),
                    string other => throw new ArgumentException($"Unknown session store kind '{other}'.")
                });
            case "sessionStore.save":
                await InteropRuntime.Resolve<IStemSessionStore>(args, "store")
                    .SaveAsync(InteropJson.RequiredStr(args, "sessionId"), InteropJson.RequiredStr(args, "serializedSession"), Token(args))
                    .ConfigureAwait(false);
                return null;
            case "sessionStore.load":
                return await InteropRuntime.Resolve<IStemSessionStore>(args, "store")
                    .LoadAsync(InteropJson.RequiredStr(args, "sessionId"), Token(args))
                    .ConfigureAwait(false);
            case "sessionStore.delete":
                return await InteropRuntime.Resolve<IStemSessionStore>(args, "store")
                    .DeleteAsync(InteropJson.RequiredStr(args, "sessionId"), Token(args))
                    .ConfigureAwait(false);
            case "sessionStore.list":
                return InteropJson.Array(await InteropRuntime.Resolve<IStemSessionStore>(args, "store")
                    .ListAsync(Token(args))
                    .ConfigureAwait(false));

            // --- Tool providers ---------------------------------------------
            case "toolProvider.create":
                return InteropRuntime.Register(new InteropToolProvider(args));
            case "toolProvider.update":
                InteropRuntime.Resolve<InteropToolProvider>(args, "provider").Update(args);
                return null;

            // --- Workflows --------------------------------------------------
            case "executor.create":
                {
                    string id = InteropJson.RequiredStr(args, "id");
                    string kind = InteropJson.RequiredStr(args, "kind");
                    StemExecutor executor = kind switch
                    {
                        "function" => new InteropFunctionExecutor(id, InteropJson.RequiredStr(args, "callback")),
                        "join" => new InteropJoinExecutor(id, InteropJson.RequiredStr(args, "callback")),
                        "agent" => new InteropAgentExecutor(
                            InteropAgents.ResolveAgent(args),
                            id,
                            InteropJson.Str(args, "promptTemplate"),
                            InteropModels.RequestFromJson(new JsonObject
                            {
                                ["prompt"] = "-",
                                ["options"] = InteropJson.Obj(args, "runOptions")?.DeepClone()
                            }).Options),
                        _ => throw new ArgumentException($"Unknown executor kind '{kind}'.")
                    };
                    return InteropWorkflowSteps.ExecutorJson(executor, kind);
                }
            case "workflowBuilder.create":
                return InteropRuntime.Register(new StemWorkflowBuilder(InteropJson.Str(args, "name"))
                    .WithJsonOptions(InteropWorkflowSteps.JsonOptions));
            case "workflowBuilder.apply":
                ApplyWorkflowCall(InteropRuntime.Resolve<StemWorkflowBuilder>(args, "builder"), InteropJson.Obj(args, "call"));
                return null;
            case "workflowBuilder.build":
                {
                    StemWorkflow workflow = InteropRuntime.Resolve<StemWorkflowBuilder>(args, "builder").Build();
                    return new JsonObject
                    {
                        ["handle"] = InteropRuntime.Register(workflow),
                        ["name"] = workflow.Name,
                        ["start"] = workflow.Start.Id,
                        ["executors"] = InteropJson.Array(workflow.Executors.Select(static executor => executor.Id))
                    };
                }
            case "workflow.run":
                {
                    StemWorkflow workflow = InteropRuntime.Resolve<StemWorkflow>(args, "workflow");
                    List<InteropEventSink> sinks = [];
                    StemWorkflowRunOptions options = InteropWorkflowSteps.RunOptions(InteropJson.Obj(args, "options"), sinks);
                    JsonNode? input = args["input"]?.DeepClone();
                    return await RunWorkflowAsync(() => workflow.RunAsync(input, options, Token(args)), sinks).ConfigureAwait(false);
                }
            case "workflow.resume":
                {
                    StemWorkflow workflow = InteropRuntime.Resolve<StemWorkflow>(args, "workflow");
                    List<InteropEventSink> sinks = [];
                    StemWorkflowRunOptions options = InteropWorkflowSteps.RunOptions(InteropJson.Obj(args, "options"), sinks);
                    StemWorkflowCheckpoint checkpoint = InteropRuntime.Resolve<StemWorkflowCheckpoint>(args, "checkpoint");
                    Dictionary<string, string> responses = InteropJson.ReadStringMap(InteropJson.Obj(args, "responses"));
                    return await RunWorkflowAsync(() => workflow.ResumeAsync(checkpoint, responses, options, Token(args)), sinks)
                        .ConfigureAwait(false);
                }
            case "workflow.resumeFromStore":
                {
                    StemWorkflow workflow = InteropRuntime.Resolve<StemWorkflow>(args, "workflow");
                    List<InteropEventSink> sinks = [];
                    StemWorkflowRunOptions options = InteropWorkflowSteps.RunOptions(InteropJson.Obj(args, "options"), sinks);
                    Dictionary<string, string> responses = InteropJson.ReadStringMap(InteropJson.Obj(args, "responses"));
                    return await RunWorkflowAsync(
                        () => workflow.ResumeAsync(
                            InteropJson.RequiredStr(args, "runId"),
                            InteropJson.RequiredStr(args, "checkpointId"),
                            InteropRuntime.Resolve<IStemWorkflowCheckpointStore>(args, "store"),
                            responses,
                            options,
                            Token(args)),
                        sinks).ConfigureAwait(false);
                }
            case "workflow.serializeCheckpoint":
                return InteropRuntime.Resolve<StemWorkflow>(args, "workflow")
                    .SerializeCheckpoint(InteropRuntime.Resolve<StemWorkflowCheckpoint>(args, "checkpoint"));
            case "workflow.deserializeCheckpoint":
                return InteropWorkflowSteps.CheckpointJson(InteropRuntime.Resolve<StemWorkflow>(args, "workflow")
                    .DeserializeCheckpoint(InteropJson.RequiredStr(args, "serializedCheckpoint")));
            case "checkpointStore.create":
                return InteropRuntime.Register(InteropJson.RequiredStr(args, "kind") switch
                {
                    "memory" => new InMemoryStemWorkflowCheckpointStore(),
                    "custom" => (IStemWorkflowCheckpointStore)new InteropCheckpointStore(InteropJson.RequiredStr(args, "callback")),
                    string other => throw new ArgumentException($"Unknown checkpoint store kind '{other}'.")
                });
            case "checkpointStore.save":
                await InteropRuntime.Resolve<IStemWorkflowCheckpointStore>(args, "store")
                    .SaveAsync(
                        InteropJson.RequiredStr(args, "runId"),
                        InteropJson.RequiredStr(args, "checkpointId"),
                        InteropJson.RequiredStr(args, "serializedCheckpoint"),
                        Token(args))
                    .ConfigureAwait(false);
                return null;
            case "checkpointStore.load":
                return await InteropRuntime.Resolve<IStemWorkflowCheckpointStore>(args, "store")
                    .LoadAsync(InteropJson.RequiredStr(args, "runId"), InteropJson.RequiredStr(args, "checkpointId"), Token(args))
                    .ConfigureAwait(false);
            case "checkpointStore.list":
                return InteropJson.Array(await InteropRuntime.Resolve<IStemWorkflowCheckpointStore>(args, "store")
                    .ListAsync(InteropJson.RequiredStr(args, "runId"), Token(args))
                    .ConfigureAwait(false));

            default:
                throw new ArgumentException($"Unsupported StemCode SDK operation '{op}'.");
        }
    }

    private static void ApplyWorkflowCall(StemWorkflowBuilder builder, JsonObject? call)
    {
        StemExecutor Executor(string name) => InteropRuntime.Resolve<StemExecutor>(call, name);
        StemExecutor[] Executors(string name) =>
            [.. InteropJson.Strings(call, name).Select(static handle => InteropRuntime.Resolve<StemExecutor>(handle))];

        switch (InteropJson.RequiredStr(call, "m"))
        {
            case "AddExecutor":
                builder.AddExecutor(Executor("executor"));
                break;
            case "AddParallel":
                builder.AddParallel(Executors("executors"));
                break;
            case "SetStart":
                builder.SetStart(Executor("executor"));
                break;
            case "AddEdge":
                if (InteropJson.Str(call, "condition") is { } condition)
                {
                    builder.AddConditionalEdge(Executor("from"), Executor("to"), value =>
                    {
                        JsonNode? result = InteropRuntime.Call(condition, "condition", new JsonObject
                        {
                            ["value"] = InteropJson.ToNode(value)
                        });
                        return result is JsonValue boolean && boolean.GetValueKind() == System.Text.Json.JsonValueKind.True;
                    });
                }
                else
                {
                    builder.AddEdge(Executor("from"), Executor("to"));
                }

                break;
            case "AddFanOut":
                builder.AddFanOut(Executor("from"), Executors("to"));
                break;
            case "AddFanIn":
                builder.AddFanIn(Executors("from"), Executor("to"));
                break;
            case string other:
                throw new ArgumentException($"Unsupported workflow builder method '{other}'.");
        }
    }

    private static async Task<JsonNode?> RunWorkflowAsync(Func<Task<StemWorkflowRunResult>> run, List<InteropEventSink> sinks)
    {
        try
        {
            return InteropWorkflowSteps.RunResultJson(await run().ConfigureAwait(false));
        }
        finally
        {
            foreach (InteropEventSink sink in sinks)
            {
                await sink.FlushAsync().ConfigureAwait(false);
            }
        }
    }

    private static CancellationToken Token(JsonObject args)
    {
        return InteropRuntime.ResolveOptional<CancellationTokenSource>(args, "cancel")?.Token ?? CancellationToken.None;
    }

    private static JsonObject Error(Exception exception)
    {
        if (exception is AggregateException { InnerExceptions.Count: 1 } aggregate)
        {
            exception = aggregate.InnerExceptions[0];
        }

        JsonObject error = new()
        {
            ["type"] = exception switch
            {
                StemStructuredOutputException => "structuredOutput",
                StemWorkflowException => "workflow",
                StemCodeInteractionRequiredException => "interactionRequired",
                InteropCallbackException => "callback",
                OperationCanceledException => "canceled",
                ObjectDisposedException => "disposed",
                ArgumentException => "argument",
                _ => "error"
            },
            ["dotnetType"] = exception.GetType().FullName,
            ["message"] = exception.Message
        };

        switch (exception)
        {
            case StemStructuredOutputException structured:
                error["details"] = new JsonObject
                {
                    ["responseText"] = structured.ResponseText,
                    ["errors"] = InteropJson.Array(structured.Errors)
                };
                break;
            case StemWorkflowException workflow:
                error["details"] = new JsonObject
                {
                    ["executorId"] = workflow.ExecutorId,
                    ["checkpoint"] = InteropWorkflowSteps.CheckpointJson(workflow.Checkpoint),
                    ["innerMessage"] = workflow.InnerException?.Message,
                    ["innerType"] = workflow.InnerException?.GetType().FullName
                };
                break;
        }

        // A failure that started in host-language code keeps a pointer to it, so
        // the binding can re-raise the original error even when .NET wrapped it.
        if (FindCallbackException(exception) is { } callbackFailure)
        {
            JsonObject details = error["details"] as JsonObject ?? [];
            details["callbackErrorType"] = callbackFailure.ErrorType;
            details["callbackMessage"] = callbackFailure.Message;
            error["details"] = details;
        }

        return error;
    }

    private static InteropCallbackException? FindCallbackException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is InteropCallbackException callback)
            {
                return callback;
            }

            if (current is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                {
                    if (FindCallbackException(inner) is { } nested)
                    {
                        return nested;
                    }
                }
            }
        }

        return null;
    }
}
