using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Sdk.Interop;

/// <summary>A tool whose implementation lives in the host language.</summary>
internal sealed class InteropTool : ITool
{
    private readonly string _callbackId;

    public InteropTool(JsonNode? spec)
    {
        Name = InteropJson.RequiredStr(spec, "name");
        Description = InteropJson.Str(spec, "description") is { Length: > 0 } description ? description : Name;
        Schema = InteropJson.SchemaText(spec, "schema") ?? "{\"type\":\"object\",\"properties\":{}}";
        _callbackId = InteropJson.RequiredStr(spec, "callback");
        PermissionRequirements = InteropJson.SchemaText(spec, "permissionRequirements") ?? new JsonObject
        {
            ["approvalMode"] = string.Equals(InteropJson.Str(spec, "approvalMode"), "requireApproval", StringComparison.OrdinalIgnoreCase)
                ? "RequireApproval"
                : "Automatic",
            ["toolTags"] = InteropJson.Array(InteropJson.Strings(spec, "tags") is { Count: > 0 } tags ? tags : ["custom"])
        }.ToJsonString();
    }

    public string Description { get; }

    public string Name { get; }

    public string PermissionRequirements { get; }

    public string Schema { get; }

    public async Task<ToolResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
    {
        try
        {
            JsonNode? result = await InteropRuntime.CallAsync(_callbackId, "tool", new JsonObject
            {
                ["toolCallId"] = context.ToolCallId,
                ["toolName"] = context.ToolName,
                ["arguments"] = JsonNode.Parse(context.Arguments.GetRawText()),
                ["executionPhase"] = InteropJson.EnumName(context.ExecutionPhase),
                ["sessionId"] = context.Session.SessionId,
                ["workspacePath"] = context.Session.WorkspacePath,
                ["workingDirectory"] = context.Session.WorkingDirectory
            }).ConfigureAwait(false);
            return InteropModels.ToolResultFromJson(result);
        }
        catch (InteropCallbackException exception)
        {
            JsonObject error = new() { ["error"] = exception.Message };
            return ToolResult.ExecutionError(
                string.IsNullOrWhiteSpace(exception.Message) ? $"Tool '{Name}' failed." : exception.Message,
                error.ToJsonString());
        }
    }
}

/// <summary>A dynamic tool provider whose tool set the host language replaces as needed.</summary>
internal sealed class InteropToolProvider : IDynamicToolProvider
{
    private readonly object _gate = new();
    private IReadOnlyList<ITool> _tools = [];
    private IReadOnlyList<DynamicToolProviderStatus> _statuses = [];
    private int _version;

    public InteropToolProvider(JsonNode? spec)
    {
        Update(spec);
    }

    public int Version => Volatile.Read(ref _version);

    public IReadOnlyList<ITool> GetTools()
    {
        lock (_gate)
        {
            return _tools;
        }
    }

    public IReadOnlyList<DynamicToolProviderStatus> GetStatuses()
    {
        lock (_gate)
        {
            return _statuses;
        }
    }

    public void Update(JsonNode? spec)
    {
        InteropTool[] tools = [.. (InteropJson.Arr(spec, "tools") ?? []).Select(static tool => new InteropTool(tool))];
        DynamicToolProviderStatus[] statuses = [.. (InteropJson.Arr(spec, "statuses") ?? []).Select(static status => new DynamicToolProviderStatus(
            InteropJson.RequiredStr(status, "name"),
            InteropJson.Str(status, "kind") ?? "custom",
            InteropJson.Bool(status, "enabled", fallback: true),
            InteropJson.Bool(status, "isAvailable", fallback: true),
            InteropJson.Int(status, "toolCount") ?? 0,
            InteropJson.Str(status, "details")))];

        lock (_gate)
        {
            _tools = tools;
            _statuses = statuses;
        }

        Interlocked.Increment(ref _version);
    }
}

/// <summary>An <see cref="IChatClient"/> whose model calls are answered by the host language.</summary>
internal sealed class InteropChatClient(string callbackId, string? defaultModelId) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "chat", new JsonObject
        {
            ["modelId"] = options?.ModelId ?? defaultModelId,
            ["messages"] = InteropJson.Array(messages.Select(static message => (JsonNode?)Message(message))),
            ["tools"] = InteropJson.Array((options?.Tools ?? []).OfType<AIFunctionDeclaration>().Select(static tool => (JsonNode?)new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["schema"] = JsonNode.Parse(tool.JsonSchema.GetRawText())
            })),
            ["reasoningEffort"] = options?.Reasoning?.Effort?.ToString()
        }).ConfigureAwait(false);

        if (result is JsonValue text && text.GetValueKind() == JsonValueKind.String)
        {
            result = new JsonObject { ["text"] = text.GetValue<string>() };
        }

        ChatResponse response = InteropModels.ChatResponseFromJson(result);
        response.ModelId ??= options?.ModelId ?? defaultModelId;
        return response;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChatResponse response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        foreach (ChatResponseUpdate update in response.ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType == typeof(ChatClientMetadata))
        {
            return new ChatClientMetadata("stemcode-interop", providerUri: null, defaultModelId: defaultModelId);
        }

        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
    }

    private static JsonObject Message(ChatMessage message)
    {
        JsonArray toolCalls = [];
        JsonArray toolResults = [];
        JsonArray attachments = [];
        System.Text.StringBuilder reasoning = new();
        foreach (AIContent content in message.Contents)
        {
            switch (content)
            {
                case TextReasoningContent reasoningContent:
                    reasoning.Append(reasoningContent.Text);
                    break;
                case FunctionCallContent call:
                    toolCalls.Add((JsonNode)new JsonObject
                    {
                        ["id"] = call.CallId,
                        ["name"] = call.Name,
                        ["arguments"] = JsonNode.Parse(Internal.ChatClientConversationProviderClient.SerializeArguments(call.Arguments))
                    });
                    break;
                case FunctionResultContent result:
                    toolResults.Add((JsonNode)new JsonObject
                    {
                        ["callId"] = result.CallId,
                        ["result"] = result.Result?.ToString()
                    });
                    break;
                case DataContent data:
                    attachments.Add((JsonNode)new JsonObject
                    {
                        ["name"] = data.Name,
                        ["mediaType"] = data.MediaType,
                        ["contentBase64"] = Convert.ToBase64String(data.Data.Span)
                    });
                    break;
            }
        }

        return new JsonObject
        {
            ["role"] = message.Role.Value,
            ["text"] = message.Text,
            ["reasoning"] = reasoning.Length == 0 ? null : reasoning.ToString(),
            ["toolCalls"] = toolCalls,
            ["toolResults"] = toolResults,
            ["attachments"] = attachments
        };
    }
}

/// <summary>Answers interactive prompts through the host language.</summary>
internal sealed class InteropInteractionHandler(string callbackId) : IAgentInteractionHandler
{
    public async Task<T> ProvideSelectionAsync<T>(SelectionPromptRequest<T> request, CancellationToken cancellationToken)
    {
        if (request.Options.Count == 0)
        {
            throw new InvalidOperationException("The selection prompt has no options.");
        }

        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "interaction", new JsonObject
        {
            ["type"] = "selection",
            ["title"] = request.Title,
            ["description"] = request.Description,
            ["defaultIndex"] = request.DefaultIndex,
            ["allowCancellation"] = request.AllowCancellation,
            ["options"] = InteropJson.Array(request.Options.Select(static option => (JsonNode?)new JsonObject
            {
                ["label"] = option.Label,
                ["description"] = option.Description,
                ["section"] = option.Section,
                ["value"] = option.Value?.ToString()
            }))
        }).ConfigureAwait(false);

        int index = result is JsonValue value && value.GetValueKind() == JsonValueKind.Number
            ? (int)value.GetValue<double>()
            : InteropJson.Int(result, "index") ?? request.DefaultIndex;
        if (index < 0 && request.AllowCancellation)
        {
            throw new OperationCanceledException("The selection prompt was cancelled.");
        }

        return request.Options[Math.Clamp(index, 0, request.Options.Count - 1)].Value;
    }

    public async Task<string> ProvideTextAsync(TextPromptRequest request, bool isSecret, CancellationToken cancellationToken)
    {
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "interaction", new JsonObject
        {
            ["type"] = "text",
            ["label"] = request.Label,
            ["description"] = request.Description,
            ["defaultValue"] = request.DefaultValue,
            ["allowCancellation"] = request.AllowCancellation,
            ["isSecret"] = isSecret
        }).ConfigureAwait(false);

        if (result is null && request.AllowCancellation)
        {
            throw new OperationCanceledException("The text prompt was cancelled.");
        }

        return result is JsonValue text && text.GetValueKind() == JsonValueKind.String
            ? text.GetValue<string>()
            : InteropJson.Str(result, "text") ?? request.DefaultValue ?? string.Empty;
    }
}

/// <summary>Forwards log entries to the host language.</summary>
internal sealed class InteropLoggerProvider(InteropEventSink sink, LogLevel minimumLevel) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(sink, minimumLevel, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(InteropEventSink sink, LogLevel minimumLevel, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= minimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            sink.Emit("log", new JsonObject
            {
                ["level"] = InteropJson.EnumName(logLevel),
                ["category"] = category,
                ["eventId"] = eventId.Id,
                ["message"] = formatter(state, exception),
                ["exception"] = exception?.ToString()
            });
        }
    }
}

/// <summary>Forwards finished SDK spans (<see cref="StemCodeObservability.ActivitySourceName"/>) to the host language.</summary>
internal sealed class InteropSpanListener : IDisposable
{
    private readonly ActivityListener _listener;

    public InteropSpanListener(InteropEventSink sink)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == StemCodeObservability.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                JsonObject tags = [];
                foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
                {
                    tags[tag.Key] = InteropJson.ToNode(tag.Value);
                }

                sink.Emit("span", new JsonObject
                {
                    ["name"] = activity.DisplayName,
                    ["operationName"] = activity.OperationName,
                    ["traceId"] = activity.TraceId.ToHexString(),
                    ["spanId"] = activity.SpanId.ToHexString(),
                    ["parentSpanId"] = activity.ParentSpanId == default ? null : activity.ParentSpanId.ToHexString(),
                    ["startTimeUtc"] = activity.StartTimeUtc.ToString("O"),
                    ["durationMs"] = activity.Duration.TotalMilliseconds,
                    ["status"] = InteropJson.EnumName(activity.Status),
                    ["statusDescription"] = activity.StatusDescription,
                    ["tags"] = tags
                });
            }
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();
}

/// <summary>Middleware, request hooks and tool approval backed by host-language callbacks.</summary>
internal static class InteropMiddleware
{
    public static StemAgentMiddleware Agent(string callbackId) => async (context, next) =>
    {
        StemResponse? last = null;
        List<string> temporaryHandles = [];
        string token = InteropRuntime.AddContinuation(async args =>
        {
            ApplyRunContext(context, args);
            last = await next(context).ConfigureAwait(false);
            return InteropModels.Response(last);
        });

        try
        {
            JsonNode? result = await InteropRuntime.CallAsync(callbackId, "agentMiddleware", RunContext(context, token, temporaryHandles))
                .ConfigureAwait(false);
            ApplyItems(context, InteropJson.Obj(result, "items"));
            return InteropModels.ResponseFromJson(result is JsonObject obj && obj.ContainsKey("response") ? obj["response"] : result, last);
        }
        finally
        {
            InteropRuntime.RemoveContinuation(token);
            ReleaseTemporary(temporaryHandles);
        }
    };

    public static StemResponseMiddleware Response(string callbackId) => async (context, response) =>
    {
        List<string> temporaryHandles = [];
        try
        {
            JsonObject args = RunContext(context, token: null, temporaryHandles);
            args["response"] = InteropModels.Response(response);
            JsonNode? result = await InteropRuntime.CallAsync(callbackId, "responseMiddleware", args).ConfigureAwait(false);
            return InteropModels.ResponseFromJson(result, response);
        }
        finally
        {
            ReleaseTemporary(temporaryHandles);
        }
    };

    public static StemModelMiddleware Model(string callbackId) => async (context, next) =>
    {
        ConversationProviderPayload? last = null;
        string token = InteropRuntime.AddContinuation(async args =>
        {
            if (args["request"] is JsonObject request)
            {
                context.Request = InteropModels.ApplyProviderRequest(request, context.Request);
            }

            last = await next(context).ConfigureAwait(false);
            return InteropModels.Payload(last, context);
        });

        try
        {
            JsonNode? result = await InteropRuntime.CallAsync(callbackId, "modelMiddleware", new JsonObject
            {
                ["next"] = token,
                ["request"] = InteropModels.ProviderRequest(context.Request)
            }).ConfigureAwait(false);
            return InteropModels.PayloadFromJson(result, context.Request, last);
        }
        finally
        {
            InteropRuntime.RemoveContinuation(token);
        }
    };

    public static StemToolMiddleware Tool(string callbackId) => async (context, next) =>
    {
        ToolInvocationResult? last = null;
        string token = InteropRuntime.AddContinuation(async args =>
        {
            if (args["toolCall"] is JsonObject toolCall)
            {
                context.ToolCall = InteropModels.ToolCallFromJson(toolCall, context.ToolCall);
            }

            last = await next(context).ConfigureAwait(false);
            return InteropModels.ToolInvocation(last);
        });

        try
        {
            JsonNode? result = await InteropRuntime.CallAsync(callbackId, "toolMiddleware", new JsonObject
            {
                ["next"] = token,
                ["toolCall"] = InteropModels.ToolCall(context.ToolCall),
                ["sessionId"] = context.SessionId,
                ["executionPhase"] = InteropJson.EnumName(context.ExecutionPhase),
                ["allowedToolNames"] = InteropJson.Array(context.AllowedToolNames.Order(StringComparer.Ordinal))
            }).ConfigureAwait(false);

            if (result is null)
            {
                return last ?? throw new InvalidOperationException("Tool middleware returned no result.");
            }

            if (InteropJson.Str(result, "deny") is { } reason)
            {
                return context.Deny(string.IsNullOrWhiteSpace(reason) ? "Denied by tool middleware." : reason);
            }

            return InteropModels.ToolInvocationFromJson(result, context.ToolCall);
        }
        finally
        {
            InteropRuntime.RemoveContinuation(token);
        }
    };

    public static Func<ConversationProviderRequest, ConversationProviderRequest> ConfigureRequest(string callbackId) => request =>
        InteropModels.ApplyProviderRequest(
            InteropRuntime.Call(callbackId, "configureRequest", new JsonObject { ["request"] = InteropModels.ProviderRequest(request) }),
            request);

    public static Action<PreparedRequestMetadata> RequestPrepared(string callbackId)
    {
        InteropEventSink sink = new(callbackId);
        return metadata => sink.Emit("requestPrepared", new JsonObject
        {
            ["provider"] = metadata.Provider,
            ["endpoint"] = metadata.Endpoint,
            ["model"] = metadata.Model,
            ["toolCount"] = metadata.ToolCount,
            ["reasoningEffort"] = metadata.ReasoningEffort,
            ["thinkingMode"] = metadata.ThinkingMode,
            ["openAiTransport"] = InteropJson.EnumName(metadata.OpenAiTransport)
        });
    }

    public static StemToolApprovalHandler ToolApproval(string callbackId) => async (request, cancellationToken) =>
    {
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "toolApproval", new JsonObject
        {
            ["agentName"] = request.AgentName,
            ["toolName"] = request.ToolName,
            ["toolKind"] = request.ToolKind,
            ["toolTags"] = InteropJson.Array(request.ToolTags),
            ["subjects"] = InteropJson.Array(request.Subjects),
            ["reason"] = request.Reason
        }).ConfigureAwait(false);

        string? choice = result is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : InteropJson.Str(result, "choice");
        return result is JsonValue boolean && boolean.GetValueKind() is JsonValueKind.True or JsonValueKind.False
            ? boolean.GetValue<bool>() ? PermissionApprovalChoice.AllowOnce : PermissionApprovalChoice.DenyOnce
            : InteropJson.ParseEnum(choice, PermissionApprovalChoice.DenyOnce);
    };

    private static JsonObject RunContext(StemAgentRunContext context, string? token, List<string> temporaryHandles)
    {
        JsonObject items = [];
        foreach ((string key, object? value) in context.Items)
        {
            items[key] = InteropJson.ToNode(value);
        }

        return new JsonObject
        {
            ["next"] = token,
            ["agent"] = InteropAgents.AgentInfo(context.Agent),
            ["request"] = InteropModels.Request(context.Request),
            ["session"] = context.Session is null ? null : InteropAgents.SessionJson(context.Session, temporaryHandles),
            ["items"] = items
        };
    }

    private static void ApplyRunContext(StemAgentRunContext context, JsonObject args)
    {
        if (args["request"] is { } request)
        {
            context.Request = InteropModels.RequestFromJson(request, context.Request);
        }

        if (args.ContainsKey("session"))
        {
            context.Session = InteropJson.Str(args, "session") is { } handle
                ? InteropRuntime.Resolve<StemSession>(handle)
                : null;
        }

        ApplyItems(context, InteropJson.Obj(args, "items"));
    }

    private static void ApplyItems(StemAgentRunContext context, JsonObject? items)
    {
        if (items is null)
        {
            return;
        }

        foreach ((string key, JsonNode? value) in items)
        {
            context.Items[key] = value is JsonValue text && text.GetValueKind() == JsonValueKind.String
                ? text.GetValue<string>()
                : value?.DeepClone();
        }
    }

    private static void ReleaseTemporary(List<string> handles)
    {
        foreach (string handle in handles)
        {
            InteropRuntime.Release(handle);
        }
    }
}
