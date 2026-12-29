using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using StemCode.Application.Backend;
using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Sdk.Events;

namespace StemCode.Sdk.Interop;

/// <summary>A client created through the bindings, with its event forwarding and listeners.</summary>
internal sealed class InteropClientEntry(StemCodeClient client, InteropEventSink? events, IReadOnlyList<IDisposable> resources)
    : IAsyncDisposable
{
    public StemCodeClient Client { get; } = client;

    public InteropEventSink? Events { get; } = events;

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync().ConfigureAwait(false);
        foreach (IDisposable resource in resources)
        {
            resource.Dispose();
        }
    }
}

/// <summary>An agent created through the bindings, with its event forwarding and listeners.</summary>
internal sealed class InteropAgentEntry(IStemAgent agent, InteropEventSink? events, IReadOnlyList<IDisposable> resources)
    : IDisposable
{
    public IStemAgent Agent { get; } = agent;

    public InteropEventSink? Events { get; } = events;

    public void Dispose()
    {
        foreach (IDisposable resource in resources)
        {
            resource.Dispose();
        }
    }
}

/// <summary>Agent, session, and builder support for the language bindings.</summary>
internal static class InteropAgents
{
    /// <summary>
    /// Replays the builder calls recorded by a binding, in order, so the result
    /// matches calling the same methods on <see cref="StemCodeClientBuilder"/>.
    /// </summary>
    public static StemCodeClientBuilder Replay(JsonNode? spec, List<IDisposable> resources)
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder();
        foreach (JsonNode? call in InteropJson.Arr(spec, "calls") ?? [])
        {
            Apply(builder, InteropJson.RequiredStr(call, "m"), call?["a"], resources);
        }

        return builder;
    }

    private static void Apply(StemCodeClientBuilder builder, string method, JsonNode? a, List<IDisposable> resources)
    {
        string? Model() => InteropJson.Str(a, "model");
        string ApiKey() => InteropJson.RequiredStr(a, "apiKey");
        string Callback() => InteropJson.RequiredStr(a, "callback");

        switch (method)
        {
            case "UseAnthropic": builder.UseAnthropic(ApiKey(), Model()); break;
            case "UseOpenAi":
                builder.UseOpenAi(ApiKey(), Model(), InteropJson.ParseEnum(InteropJson.Str(a, "transport"), OpenAiTransport.ChatCompletions));
                break;
            case "UseGoogleAiStudio": builder.UseGoogleAiStudio(ApiKey(), Model()); break;
            case "UseOpenRouter": builder.UseOpenRouter(ApiKey(), Model()); break;
            case "UseDeepSeek": builder.UseDeepSeek(ApiKey(), Model()); break;
            case "UseGroq": builder.UseGroq(ApiKey(), Model()); break;
            case "UseCerebras": builder.UseCerebras(ApiKey(), Model()); break;
            case "UseOllama": builder.UseOllama(InteropJson.Str(a, "baseUrl"), Model()); break;
            case "UseLmStudio": builder.UseLmStudio(InteropJson.Str(a, "baseUrl"), Model()); break;
            case "UseOpenAiCompatible": builder.UseOpenAiCompatible(InteropJson.RequiredStr(a, "baseUrl"), ApiKey(), Model()); break;
            case "UseProvider":
                builder.UseProvider(
                    ProviderProfile(a),
                    InteropJson.Str(a, "apiKey"),
                    Model());
                break;
            case "UseChatClient":
                builder.UseChatClient(new InteropChatClient(Callback(), InteropJson.Str(a, "modelId")), InteropJson.Str(a, "modelId"));
                break;
            case "WithModel": builder.WithModel(InteropJson.RequiredStr(a, "modelId")); break;
            case "WithWorkspace": builder.WithWorkspace(InteropJson.RequiredStr(a, "path")); break;
            case "WithProfile": builder.WithProfile(InteropJson.RequiredStr(a, "name")); break;
            case "UseProfile": builder.UseProfile(Profile(InteropJson.Obj(a, "profile"))); break;
            case "WithoutProfile": builder.WithoutProfile(); break;
            case "WithoutTools": builder.WithoutTools(); break;
            case "UseBuildTool": builder.UseBuildTool(); break;
            case "WithThinkingMode": builder.WithThinkingMode(InteropJson.RequiredStr(a, "mode")); break;
            case "WithThinkingEnabled": builder.WithThinkingEnabled(InteropJson.Bool(a, "enabled")); break;
            case "WithReasoningEffort": builder.WithReasoningEffort(InteropJson.RequiredStr(a, "effort")); break;
            case "ResumeSession": builder.ResumeSession(InteropJson.RequiredStr(a, "sectionId")); break;
            case "WithSystemPrompt": builder.WithSystemPrompt(InteropJson.RequiredStr(a, "prompt")); break;
            case "WithExactSystemPrompt": builder.WithExactSystemPrompt(InteropJson.RequiredStr(a, "prompt")); break;
            case "UseStemCodeSystemPrompt": builder.UseStemCodeSystemPrompt(); break;
            case "WithoutSystemPrompt": builder.WithoutSystemPrompt(); break;
            case "AutoApproveTools": builder.AutoApproveTools(); break;
            case "UseInMemoryStorage": builder.UseInMemoryStorage(); break;
            case "DisableConversationPersistence": builder.DisableConversationPersistence(); break;
            case "DisableEventLogging": builder.DisableEventLogging(); break;
            case "ConfigureRequest": builder.ConfigureRequest(InteropMiddleware.ConfigureRequest(Callback())); break;
            case "OnRequestPrepared": builder.OnRequestPrepared(InteropMiddleware.RequestPrepared(Callback())); break;
            case "UseAgentMiddleware": builder.UseAgentMiddleware(InteropMiddleware.Agent(Callback())); break;
            case "UseModelMiddleware": builder.UseModelMiddleware(InteropMiddleware.Model(Callback())); break;
            case "UseToolMiddleware": builder.UseToolMiddleware(InteropMiddleware.Tool(Callback())); break;
            case "UseResponseMiddleware": builder.UseResponseMiddleware(InteropMiddleware.Response(Callback())); break;
            case "AddTool": builder.AddTool(new InteropTool(InteropJson.Obj(a, "tool"))); break;
            case "AddToolProvider": builder.AddToolProvider(InteropRuntime.Resolve<InteropToolProvider>(a, "provider")); break;
            case "AddMcpServer": builder.AddMcpServer(McpServer(InteropJson.Obj(a, "server"))); break;
            case "UseInteractionHandler": builder.UseInteractionHandler(new InteropInteractionHandler(Callback())); break;
            case "UseToolApproval": builder.UseToolApproval(InteropMiddleware.ToolApproval(Callback())); break;
            case "WithLogging":
                {
                    InteropEventSink sink = new(Callback());
                    LogLevel minimum = InteropJson.ParseEnum(InteropJson.Str(a, "minimumLevel"), LogLevel.Information);
                    builder.WithLogging(logging => logging
                        .SetMinimumLevel(minimum)
                        .AddProvider(new InteropLoggerProvider(sink, minimum)));
                    break;
                }

            case "WithOpenTelemetryTracing":
                builder.WithOpenTelemetryTracing();
                if (InteropJson.Str(a, "callback") is { } spanCallback)
                {
                    resources.Add(new InteropSpanListener(new InteropEventSink(spanCallback)));
                }

                break;
            case "EnableProductTelemetry": builder.EnableProductTelemetry(); break;
            case "WithAppSurface": builder.WithAppSurface(InteropJson.RequiredStr(a, "appSurface")); break;
            default:
                throw new ArgumentException($"Unsupported builder method '{method}'.");
        }
    }

    public static AgentProviderProfile ProviderProfile(JsonNode? a)
    {
        return new AgentProviderProfile(
            ProviderKindFromName(InteropJson.RequiredStr(a, "providerKind")),
            InteropJson.Str(a, "baseUrl"),
            InteropJson.ParseEnum(InteropJson.Str(a, "openAiTransport"), OpenAiTransport.ChatCompletions));
    }

    public static ProviderKind ProviderKindFromName(string name)
    {
        return name.Replace("-", string.Empty, StringComparison.Ordinal)
                .Replace("_", string.Empty, StringComparison.Ordinal)
                .ToLowerInvariant() switch
            {
                "openai" => ProviderKind.OpenAi,
                "openaicompatible" => ProviderKind.OpenAiCompatible,
                "googleaistudio" or "google" or "gemini" => ProviderKind.GoogleAiStudio,
                "anthropic" => ProviderKind.Anthropic,
                "openrouter" => ProviderKind.OpenRouter,
                "ollama" => ProviderKind.Ollama,
                "ollamacloud" => ProviderKind.OllamaCloud,
                "cerebras" => ProviderKind.Cerebras,
                "groq" => ProviderKind.Groq,
                "lmstudio" => ProviderKind.LmStudio,
                "deepseek" => ProviderKind.DeepSeek,
                "kilocode" => ProviderKind.KiloCode,
                "opencodezen" => ProviderKind.OpenCodeZen,
                _ => InteropJson.ParseEnum(name, ProviderKind.OpenAiCompatible)
            };
    }

    private static AgentProfile Profile(JsonObject? profile)
    {
        if (profile is null)
        {
            throw new ArgumentException("UseProfile needs a profile.");
        }

        AgentProfile defaults = new();
        return new AgentProfile
        {
            Name = InteropJson.Str(profile, "name") ?? defaults.Name,
            Mode = InteropJson.ParseEnum(InteropJson.Str(profile, "mode"), defaults.Mode),
            Description = InteropJson.Str(profile, "description") ?? defaults.Description,
            SystemPrompt = InteropJson.Str(profile, "systemPrompt"),
            EnabledTools = new HashSet<string>(InteropJson.Strings(profile, "enabledTools"), StringComparer.Ordinal),
            AllowDynamicTools = InteropJson.Bool(profile, "allowDynamicTools"),
            IncludeWorkspaceContext = InteropJson.Bool(profile, "includeWorkspaceContext"),
            PermissionIntent = new AgentProfilePermissionOverlay(
                InteropJson.ParseEnum(InteropJson.Str(profile, "editMode"), defaults.PermissionIntent.EditMode),
                InteropJson.ParseEnum(InteropJson.Str(profile, "shellMode"), defaults.PermissionIntent.ShellMode),
                InteropJson.Str(profile, "behaviorIntent") ?? defaults.PermissionIntent.BehaviorIntent),
            FullToolOutput = InteropJson.OptionalBool(profile, "fullToolOutput"),
            Persistence = InteropJson.ParseEnum(InteropJson.Str(profile, "persistence"), PersistenceMode.Default)
        };
    }

    private static BackendMcpServerConfiguration McpServer(JsonObject? server)
    {
        BackendMcpServerConfiguration configuration = new(InteropJson.RequiredStr(server, "name"));
        void Set(string property, Action apply)
        {
            if (InteropJson.Has(server, property))
            {
                apply();
                configuration.Mark(char.ToUpperInvariant(property[0]) + property[1..]);
            }
        }

        Set("command", () => configuration.Command = InteropJson.Str(server, "command"));
        Set("url", () => configuration.Url = InteropJson.Str(server, "url"));
        Set("cwd", () => configuration.Cwd = InteropJson.Str(server, "cwd"));
        Set("bearerTokenEnvVar", () => configuration.BearerTokenEnvVar = InteropJson.Str(server, "bearerTokenEnvVar"));
        Set("defaultToolsApprovalMode", () => configuration.DefaultToolsApprovalMode = InteropJson.Str(server, "defaultToolsApprovalMode"));
        Set("source", () => configuration.Source = InteropJson.Str(server, "source"));
        Set("enabled", () => configuration.Enabled = InteropJson.Bool(server, "enabled", fallback: true));
        Set("required", () => configuration.Required = InteropJson.Bool(server, "required"));
        Set("startupTimeoutSeconds", () => configuration.StartupTimeoutSeconds = InteropJson.Int(server, "startupTimeoutSeconds") ?? 10);
        Set("toolTimeoutSeconds", () => configuration.ToolTimeoutSeconds = InteropJson.Int(server, "toolTimeoutSeconds") ?? 60);
        Set("args", () => configuration.Args.AddRange(InteropJson.Strings(server, "args")));
        Set("enabledTools", () => configuration.EnabledTools.AddRange(InteropJson.Strings(server, "enabledTools")));
        Set("disabledTools", () => configuration.DisabledTools.AddRange(InteropJson.Strings(server, "disabledTools")));
        Set("envVars", () => configuration.EnvVars.AddRange(InteropJson.Strings(server, "envVars")));
        Set("env", () => Copy(InteropJson.Obj(server, "env"), configuration.Env));
        Set("httpHeaders", () => Copy(InteropJson.Obj(server, "httpHeaders"), configuration.HttpHeaders));
        Set("envHttpHeaders", () => Copy(InteropJson.Obj(server, "envHttpHeaders"), configuration.EnvHttpHeaders));
        Set("toolApprovalModes", () => Copy(InteropJson.Obj(server, "toolApprovalModes"), configuration.ToolApprovalModes));
        return configuration;
    }

    private static void Copy(JsonObject? source, Dictionary<string, string> target)
    {
        foreach ((string key, string value) in InteropJson.ReadStringMap(source))
        {
            target[key] = value;
        }
    }

    // --- Events ----------------------------------------------------------

    public static void AttachEvents(StemCodeClient client, InteropEventSink sink, string? sessionId)
    {
        JsonObject With(JsonObject payload)
        {
            if (sessionId is not null)
            {
                payload["sessionId"] = sessionId;
            }

            return payload;
        }

        client.ReasoningReceived += (_, e) => sink.Emit("reasoning", With(new JsonObject { ["reasoningText"] = e.ReasoningText }));
        client.AssistantMessageChunkReceived += (_, e) => sink.Emit("assistantMessageChunk", With(new JsonObject { ["text"] = e.Text }));
        client.ToolCallsStarted += (_, e) => sink.Emit("toolCallsStarted", With(new JsonObject
        {
            ["toolCalls"] = InteropJson.Array(e.ToolCalls.Select(static call => (JsonNode?)InteropModels.ToolCall(call)))
        }));
        client.ToolResultsReceived += (_, e) => sink.Emit("toolResults", With(InteropModels.ToolBatch(e.Results)));
        client.ExecutionPlanUpdated += (_, e) => sink.Emit("executionPlanUpdated", With(new JsonObject { ["displayText"] = e.Progress.ToString() }));
        client.ProviderRetry += (_, e) => sink.Emit("providerRetry", With(new JsonObject { ["displayText"] = e.Progress.ToString() }));
        client.StatusMessage += (_, e) => sink.Emit("statusMessage", With(new JsonObject
        {
            ["severity"] = e.Severity.ToString(),
            ["message"] = e.Message
        }));
    }

    // --- Agents and sessions ----------------------------------------------

    public static JsonObject AgentInfo(IStemAgent agent)
    {
        return new JsonObject
        {
            ["id"] = agent.Id,
            ["name"] = agent.Name,
            ["description"] = agent.Description
        };
    }

    public static JsonObject AgentJson(InteropAgentEntry entry)
    {
        JsonObject info = AgentInfo(entry.Agent);
        info["handle"] = InteropRuntime.Register(entry);
        return info;
    }

    public static IStemAgent ResolveAgent(JsonNode? args, string name = "agent")
    {
        return InteropRuntime.Resolve<InteropAgentEntry>(args, name).Agent;
    }

    /// <summary>
    /// Describes a session. Sessions not yet known to the binding get a handle;
    /// it is added to <paramref name="temporaryHandles"/> so it can be released
    /// after a callback that only borrowed the session.
    /// </summary>
    public static JsonObject SessionJson(StemSession session, List<string>? temporaryHandles = null)
    {
        bool known = InteropRuntime.IsRegistered(session);
        string handle = InteropRuntime.Register(session);
        if (!known)
        {
            temporaryHandles?.Add(handle);
        }

        JsonObject json = new()
        {
            ["handle"] = handle,
            ["id"] = session.Id,
            ["agentId"] = session.AgentId,
            ["metadata"] = InteropJson.StringMap(session.Metadata),
            ["isDisposed"] = session.IsDisposed
        };

        switch (session)
        {
            case StemCodeAgentSession stemCodeSession:
                json["turnCount"] = stemCodeSession.TurnCount;
                json["info"] = stemCodeSession.Info is null ? null : InteropModels.Session(stemCodeSession.Info);
                break;
            case InteropScriptSession scriptSession:
                json["state"] = scriptSession.State;
                break;
        }

        return json;
    }

    public static JsonObject? SessionJsonOrNull(StemSession? session) => session is null ? null : SessionJson(session);
}

/// <summary>A session of an agent implemented in the host language. Its state is a string the agent owns.</summary>
internal sealed class InteropScriptSession(string id, string agentId) : StemSession(id, agentId)
{
    public string? State { get; set; }
}

/// <summary>
/// An agent implemented in the host language. The binding answers
/// <c>createSession</c> and <c>run</c> callbacks; StemCode supplies session
/// locking, middleware, serialization, cloning, and workflow integration.
/// </summary>
internal sealed class InteropScriptAgent(string callbackId, string? name, string? id, string? description)
    : StemAgentBase(name, id, description)
{
    public override async ValueTask<StemSession> CreateSessionAsync(CancellationToken cancellationToken = default)
    {
        InteropScriptSession session = new(Guid.NewGuid().ToString("D"), Id);
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "createSession", new JsonObject
        {
            ["sessionId"] = session.Id
        }).ConfigureAwait(false);
        Apply(session, result);
        return session;
    }

    protected override async Task<StemResponse> RunCoreAsync(
        StemRequest request,
        StemSession session,
        CancellationToken cancellationToken)
    {
        InteropScriptSession scriptSession = (InteropScriptSession)session;
        Action<string>? onText = request.Options?.OnAssistantText;
        string emitToken = InteropRuntime.AddContinuation(args =>
        {
            if (InteropJson.Str(args, "text") is { Length: > 0 } text)
            {
                onText?.Invoke(text);
            }

            return Task.FromResult<JsonNode?>(null);
        });

        List<string> temporaryHandles = [];
        try
        {
            JsonNode? result = await InteropRuntime.CallAsync(callbackId, "run", new JsonObject
            {
                ["emit"] = emitToken,
                ["request"] = InteropModels.Request(request),
                ["session"] = InteropAgents.SessionJson(session, temporaryHandles)
            }).ConfigureAwait(false);

            Apply(scriptSession, result);
            JsonNode? response = result is JsonObject obj && obj.ContainsKey("response") ? obj["response"] : result;
            return InteropModels.ResponseFromJson(response);
        }
        finally
        {
            InteropRuntime.RemoveContinuation(emitToken);
            foreach (string handle in temporaryHandles)
            {
                InteropRuntime.Release(handle);
            }
        }
    }

    protected override ValueTask<string?> SerializeSessionStateAsync(StemSession session, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(((InteropScriptSession)session).State);
    }

    protected override ValueTask<StemSession> RestoreSessionAsync(string sessionId, string? state, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<StemSession>(new InteropScriptSession(sessionId, Id) { State = state });
    }

    private static void Apply(InteropScriptSession session, JsonNode? result)
    {
        if (result is not JsonObject obj)
        {
            return;
        }

        if (obj.ContainsKey("state"))
        {
            session.State = InteropJson.Str(obj, "state");
        }

        if (InteropJson.Obj(obj, "metadata") is { } metadata)
        {
            session.Metadata.Clear();
            foreach ((string key, string value) in InteropJson.ReadStringMap(metadata))
            {
                session.Metadata[key] = value;
            }
        }
    }
}

/// <summary>A session store implemented in the host language.</summary>
internal sealed class InteropSessionStore(string callbackId) : IStemSessionStore
{
    public async ValueTask SaveAsync(string sessionId, string serializedSession, CancellationToken cancellationToken = default)
    {
        await InteropRuntime.CallAsync(callbackId, "save", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["serializedSession"] = serializedSession
        }).ConfigureAwait(false);
    }

    public async ValueTask<string?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "load", new JsonObject { ["sessionId"] = sessionId })
            .ConfigureAwait(false);
        return result is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : null;
    }

    public async ValueTask<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "delete", new JsonObject { ["sessionId"] = sessionId })
            .ConfigureAwait(false);
        return result is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.True;
    }

    public async ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        JsonNode? result = await InteropRuntime.CallAsync(callbackId, "list", []).ConfigureAwait(false);
        return result is JsonArray array
            ? [.. array.Select(static item => item?.GetValue<string>()).Where(static item => item is not null).Select(static item => item!)]
            : [];
    }
}
