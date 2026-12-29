using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StemCode.Application.Abstractions;
using StemCode.Application.Backend;
using StemCode.Application.Models;
using StemCode.Application.Profiles;
using StemCode.Domain.Models;
using StemCode.Infrastructure.Configuration;
using StemCode.Infrastructure.Telemetry;
using StemCode.Sdk.Internal;

namespace StemCode.Sdk;

/// <summary>
/// Fluent builder for a <see cref="StemCodeClient"/>. Configure a provider and
/// model, optionally a workspace, agent profile, custom tools, MCP servers, and
/// DI overrides, then call <see cref="Build"/>.
/// </summary>
public sealed class StemCodeClientBuilder
{
    private readonly List<ITool> _toolInstances = [];
    private readonly List<Func<IServiceProvider, ITool>> _toolFactories = [];
    private readonly List<IDynamicToolProvider> _toolProviders = [];
    private readonly List<BackendMcpServerConfiguration> _mcpServers = [];
    private readonly List<Action<IServiceCollection>> _serviceConfigurations = [];
    private readonly List<Action<ILoggingBuilder>> _loggingConfigurations = [];
    private readonly List<IAgentProfile> _customProfiles = [];
    private readonly List<Func<ConversationProviderRequest, ConversationProviderRequest>> _requestTransforms = [];
    private readonly List<Action<PreparedRequestMetadata>> _requestDiagnostics = [];
    private readonly List<StemAgentMiddleware> _agentMiddleware = [];
    private readonly List<StemModelMiddleware> _modelMiddleware = [];
    private readonly List<StemToolMiddleware> _toolMiddleware = [];
    private readonly List<StemResponseMiddleware> _responseMiddleware = [];

    private AgentProviderProfile? _explicitProfile;
    private ProviderKind? _providerKind;
    private string? _baseUrl;
    private OpenAiTransport _openAiTransport = OpenAiTransport.ChatCompletions;
    private string? _apiKey;
    private string? _model;
    private string? _workspace;
    private string? _profileName = SdkAgentProfiles.CompletionName;
    private string? _thinkingMode;
    private string? _reasoningEffort;
    private string? _sectionId;
    private ConversationSystemPromptMode? _systemPromptMode;
    private string? _systemPrompt;
    private bool _autoApproveTools;
    private bool _productTelemetryEnabled;
    private bool _openTelemetryTracingEnabled;
    private bool _useInMemoryStorage;
    private bool _disableEventLogging;
    private string _appSurface = BackendRuntimeOptions.SdkSurface;
    private IAgentInteractionHandler? _interactionHandler;
    private StemToolApprovalHandler? _toolApprovalHandler;
    private Microsoft.Extensions.AI.IChatClient? _chatClient;
    private ConversationSectionSnapshot? _seedSnapshot;

    // --- Providers -------------------------------------------------------

    /// <summary>Use Anthropic (Claude) with an API key.</summary>
    public StemCodeClientBuilder UseAnthropic(string apiKey, string? model = null)
    {
        return SetProvider(ProviderKind.Anthropic, apiKey, baseUrl: null, model);
    }

    /// <summary>Use the official OpenAI API with an API key.</summary>
    public StemCodeClientBuilder UseOpenAi(
        string apiKey,
        string? model = null,
        OpenAiTransport transport = OpenAiTransport.ChatCompletions)
    {
        return SetProvider(ProviderKind.OpenAi, apiKey, baseUrl: null, model, transport);
    }

    /// <summary>Use Google AI Studio (Gemini) with an API key.</summary>
    public StemCodeClientBuilder UseGoogleAiStudio(string apiKey, string? model = null)
    {
        return SetProvider(ProviderKind.GoogleAiStudio, apiKey, baseUrl: null, model);
    }

    /// <summary>Use OpenRouter with an API key.</summary>
    public StemCodeClientBuilder UseOpenRouter(string apiKey, string? model = null)
    {
        return SetProvider(ProviderKind.OpenRouter, apiKey, baseUrl: null, model);
    }

    /// <summary>Use DeepSeek with an API key.</summary>
    public StemCodeClientBuilder UseDeepSeek(string apiKey, string? model = null)
    {
        return SetProvider(ProviderKind.DeepSeek, apiKey, baseUrl: null, model);
    }

    /// <summary>Use Groq with an API key.</summary>
    public StemCodeClientBuilder UseGroq(string apiKey, string? model = null)
    {
        return SetProvider(ProviderKind.Groq, apiKey, baseUrl: null, model);
    }

    /// <summary>Use Cerebras with an API key.</summary>
    public StemCodeClientBuilder UseCerebras(string apiKey, string? model = null)
    {
        return SetProvider(ProviderKind.Cerebras, apiKey, baseUrl: null, model);
    }

    /// <summary>Use a local Ollama server. No API key is required.</summary>
    public StemCodeClientBuilder UseOllama(string? baseUrl = null, string? model = null)
    {
        return SetProvider(ProviderKind.Ollama, apiKey: null, baseUrl, model);
    }

    /// <summary>Use a local LM Studio server. No API key is required.</summary>
    public StemCodeClientBuilder UseLmStudio(string? baseUrl = null, string? model = null)
    {
        return SetProvider(ProviderKind.LmStudio, apiKey: null, baseUrl, model);
    }

    /// <summary>Use any OpenAI-compatible endpoint with a base URL and API key.</summary>
    public StemCodeClientBuilder UseOpenAiCompatible(string baseUrl, string apiKey, string? model = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        return SetProvider(ProviderKind.OpenAiCompatible, apiKey, baseUrl, model);
    }

    /// <summary>
    /// Sends every model call through a Microsoft.Extensions.AI
    /// <see cref="Microsoft.Extensions.AI.IChatClient"/> instead of a built-in
    /// provider transport, so any client from that ecosystem (with its own
    /// middleware such as caching, telemetry, or rate limiting) can drive the
    /// agent. Tool calls, streaming, reasoning, and usage are mapped both ways.
    /// No network model discovery is performed: the model is
    /// <paramref name="modelId"/>, else the client's default model id.
    /// </summary>
    public StemCodeClientBuilder UseChatClient(Microsoft.Extensions.AI.IChatClient chatClient, string? modelId = null)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        string resolvedModel = Normalize(modelId)
            ?? Normalize((chatClient.GetService(typeof(Microsoft.Extensions.AI.ChatClientMetadata)) as Microsoft.Extensions.AI.ChatClientMetadata)?.DefaultModelId)
            ?? "chat-client";
        SetProvider(ProviderKind.OpenAiCompatible, apiKey: "chat-client", baseUrl: "http://chat-client.invalid/v1", resolvedModel);
        _model = resolvedModel;
        _chatClient = chatClient;
        return this;
    }

    /// <summary>Use an explicitly constructed provider profile.</summary>
    public StemCodeClientBuilder UseProvider(
        AgentProviderProfile profile,
        string? apiKey = null,
        string? model = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _chatClient = null;
        _explicitProfile = profile;
        _providerKind = profile.ProviderKind;
        _baseUrl = profile.BaseUrl;
        _openAiTransport = profile.OpenAiTransport;
        _apiKey = Normalize(apiKey) ?? _apiKey;
        _model = Normalize(model) ?? _model;
        return this;
    }

    // --- Session / model options ----------------------------------------

    /// <summary>Sets the preferred model id (overrides any model passed to a Use* method).</summary>
    public StemCodeClientBuilder WithModel(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        _model = modelId.Trim();
        return this;
    }

    /// <summary>Pins the agent's workspace root to a specific directory.</summary>
    public StemCodeClientBuilder WithWorkspace(string workspacePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        _workspace = workspacePath.Trim();
        return this;
    }

    /// <summary>Selects a built-in agent profile (for example "build" or "plan").</summary>
    public StemCodeClientBuilder WithProfile(string profileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        _profileName = profileName.Trim();
        return this;
    }

    /// <summary>Selects a caller-defined profile without requiring a profile file.</summary>
    public StemCodeClientBuilder UseProfile(AgentProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.Description);

        _customProfiles.RemoveAll(candidate =>
            string.Equals(candidate.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        _customProfiles.Add(profile);
        _profileName = profile.Name.Trim();
        if (profile.Persistence == PersistenceMode.MemoryOnly)
        {
            _useInMemoryStorage = true;
            _disableEventLogging = true;
        }

        return this;
    }

    /// <summary>Uses the neutral, tool-free SDK completion profile.</summary>
    public StemCodeClientBuilder WithoutProfile()
    {
        _profileName = SdkAgentProfiles.CompletionName;
        return this;
    }

    /// <summary>Disables built-in, custom, and MCP tools for this client.</summary>
    public StemCodeClientBuilder WithoutTools()
    {
        return WithoutProfile();
    }

    /// <summary>
    /// Uses StemCode's full build-tool agent preset: repository editing,
    /// filesystem/search, shell execution, browser/web search, planning, memory,
    /// code intelligence, and subagent orchestration tools.
    /// </summary>
    public StemCodeClientBuilder UseBuildTool()
    {
        _profileName = StemCodeBuildTools.ProfileName;
        return this;
    }

    /// <summary>Enables or disables provider thinking independently of reasoning effort.</summary>
    public StemCodeClientBuilder WithThinkingMode(string thinkingMode)
    {
        _thinkingMode = ThinkingModeOptions.NormalizeOrThrow(thinkingMode);
        return this;
    }

    /// <summary>Enables or disables provider thinking independently of reasoning effort.</summary>
    public StemCodeClientBuilder WithThinkingEnabled(bool enabled)
    {
        _thinkingMode = enabled ? ThinkingModeOptions.On : ThinkingModeOptions.Off;
        return this;
    }

    /// <summary>Sets provider reasoning effort with compile-time validated values.</summary>
    public StemCodeClientBuilder WithReasoningEffort(ReasoningEffort reasoningEffort)
    {
        _reasoningEffort = reasoningEffort switch
        {
            ReasoningEffort.None => ReasoningEffortOptions.None,
            ReasoningEffort.Minimal => ReasoningEffortOptions.Minimal,
            ReasoningEffort.Low => ReasoningEffortOptions.Low,
            ReasoningEffort.Medium => ReasoningEffortOptions.Medium,
            ReasoningEffort.High => ReasoningEffortOptions.High,
            ReasoningEffort.XHigh => ReasoningEffortOptions.XHigh,
            ReasoningEffort.Max => ReasoningEffortOptions.Max,
            _ => throw new ArgumentOutOfRangeException(nameof(reasoningEffort))
        };
        return this;
    }

    /// <summary>Sets provider reasoning effort.</summary>
    public StemCodeClientBuilder WithReasoningEffort(string reasoningEffort)
    {
        _reasoningEffort = ReasoningEffortOptions.NormalizeOrThrow(reasoningEffort);
        return this;
    }

    /// <summary>Resumes a previously persisted session/section by id instead of creating a new one.</summary>
    public StemCodeClientBuilder ResumeSession(string sectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionId);
        _sectionId = sectionId.Trim();
        return this;
    }

    /// <summary>
    /// Sends the supplied system prompt without StemCode identity, profile,
    /// workspace, planning, memory, or state additions.
    /// </summary>
    public StemCodeClientBuilder WithSystemPrompt(string systemPrompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        _systemPromptMode = ConversationSystemPromptMode.Exact;
        _systemPrompt = systemPrompt.Trim();
        return this;
    }

    /// <summary>Sends the supplied system prompt exactly as written.</summary>
    public StemCodeClientBuilder WithExactSystemPrompt(string systemPrompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        _systemPromptMode = ConversationSystemPromptMode.Exact;
        _systemPrompt = systemPrompt;
        return this;
    }

    /// <summary>Uses StemCode's built-in coding-agent base system prompt.</summary>
    public StemCodeClientBuilder UseStemCodeSystemPrompt()
    {
        _systemPromptMode = ConversationSystemPromptMode.StemCode;
        _systemPrompt = null;
        return this;
    }

    /// <summary>Uses no configured base system prompt. This is the SDK default.</summary>
    public StemCodeClientBuilder WithoutSystemPrompt()
    {
        _systemPromptMode = ConversationSystemPromptMode.None;
        _systemPrompt = null;
        return this;
    }

    /// <summary>
    /// Auto-approves every tool execution. Use only for trusted, sandboxed, or
    /// fully automated scenarios — it bypasses interactive permission prompts.
    /// </summary>
    public StemCodeClientBuilder AutoApproveTools()
    {
        _autoApproveTools = true;
        return this;
    }

    /// <summary>Keeps conversation/session state in this client process and performs no disk event logging.</summary>
    public StemCodeClientBuilder UseInMemoryStorage()
    {
        _useInMemoryStorage = true;
        _disableEventLogging = true;
        return this;
    }

    /// <summary>Prevents conversation and session state from being written to disk.</summary>
    public StemCodeClientBuilder DisableConversationPersistence()
    {
        _useInMemoryStorage = true;
        return this;
    }

    /// <summary>Disables trajectory/event and tool-audit logging.</summary>
    public StemCodeClientBuilder DisableEventLogging()
    {
        _disableEventLogging = true;
        return this;
    }

    // --- Extensibility ---------------------------------------------------

    /// <summary>Transforms the final provider request immediately before it is sent.</summary>
    public StemCodeClientBuilder ConfigureRequest(
        Func<ConversationProviderRequest, ConversationProviderRequest> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        _requestTransforms.Add(transform);
        return this;
    }

    /// <summary>Observes prompt-free metadata for the final transformed provider request.</summary>
    public StemCodeClientBuilder OnRequestPrepared(Action<PreparedRequestMetadata> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _requestDiagnostics.Add(callback);
        return this;
    }

    /// <summary>
    /// Adds middleware around each agent run (see <see cref="BuildAgent"/>). The
    /// first one added runs outermost. It can rewrite the request, swap the
    /// session, short-circuit, retry, or post-process the response.
    /// </summary>
    public StemCodeClientBuilder UseAgentMiddleware(StemAgentMiddleware middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _agentMiddleware.Add(middleware);
        return this;
    }

    /// <summary>
    /// Adds middleware around every model call made by clients and agents built
    /// here, including title generation. It sees the final provider request and
    /// can rewrite it, short-circuit with its own payload, cache, or retry.
    /// </summary>
    public StemCodeClientBuilder UseModelMiddleware(StemModelMiddleware middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _modelMiddleware.Add(middleware);
        return this;
    }

    /// <summary>
    /// Adds middleware around every tool call. It runs before permission checks,
    /// approval, hooks, and the tool itself, and can audit, deny, rewrite
    /// arguments, or replace the result.
    /// </summary>
    public StemCodeClientBuilder UseToolMiddleware(StemToolMiddleware middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _toolMiddleware.Add(middleware);
        return this;
    }

    /// <summary>Adds a transform applied, in order, to the final response of each agent run.</summary>
    public StemCodeClientBuilder UseResponseMiddleware(StemResponseMiddleware middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);
        _responseMiddleware.Add(middleware);
        return this;
    }

    /// <summary>Registers a custom tool instance the agent can call.</summary>
    public StemCodeClientBuilder AddTool(ITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        _toolInstances.Add(tool);
        return this;
    }

    /// <summary>Registers a custom tool resolved from the DI container.</summary>
    public StemCodeClientBuilder AddTool(Func<IServiceProvider, ITool> toolFactory)
    {
        ArgumentNullException.ThrowIfNull(toolFactory);
        _toolFactories.Add(toolFactory);
        return this;
    }

    /// <summary>Registers a provider that contributes tools dynamically.</summary>
    public StemCodeClientBuilder AddToolProvider(IDynamicToolProvider toolProvider)
    {
        ArgumentNullException.ThrowIfNull(toolProvider);
        _toolProviders.Add(toolProvider);
        return this;
    }

    /// <summary>Adds a Model Context Protocol (MCP) server available to this session.</summary>
    public StemCodeClientBuilder AddMcpServer(BackendMcpServerConfiguration mcpServer)
    {
        ArgumentNullException.ThrowIfNull(mcpServer);
        _mcpServers.Add(mcpServer);
        return this;
    }

    /// <summary>
    /// Escape hatch to register or override any service in the agent's DI
    /// container. Runs after all built-in registrations, so it can replace them
    /// (for example to inject a fake provider client in tests).
    /// </summary>
    public StemCodeClientBuilder ConfigureServices(Action<IServiceCollection> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _serviceConfigurations.Add(configure);
        return this;
    }

    /// <summary>Supplies a handler that answers interactive prompts programmatically.</summary>
    public StemCodeClientBuilder UseInteractionHandler(IAgentInteractionHandler interactionHandler)
    {
        ArgumentNullException.ThrowIfNull(interactionHandler);
        _interactionHandler = interactionHandler;
        return this;
    }

    /// <summary>
    /// Supplies the decision for tool calls whose permission policy requires
    /// approval, instead of the interactive approval prompt. Not consulted for
    /// calls that are allowed or denied outright, or when
    /// <see cref="AutoApproveTools"/> is set.
    /// </summary>
    public StemCodeClientBuilder UseToolApproval(StemToolApprovalHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _toolApprovalHandler = handler;
        return this;
    }

    // --- Observability ---------------------------------------------------

    /// <summary>
    /// Configures logging for the SDK host. Logging is opt-in for embedders; use
    /// this to add console, file, OpenTelemetry, or any other
    /// <see cref="ILoggerProvider"/> supported by Microsoft.Extensions.Logging.
    /// </summary>
    public StemCodeClientBuilder WithLogging(Action<ILoggingBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _loggingConfigurations.Add(configure);
        return this;
    }

    /// <summary>
    /// Emits SDK observability spans through <see cref="StemCodeObservability.ActivitySourceName"/>.
    /// Consumers can export these activities with OpenTelemetry by adding that
    /// source name to their tracer provider.
    /// </summary>
    public StemCodeClientBuilder WithOpenTelemetryTracing()
    {
        _openTelemetryTracingEnabled = true;
        return this;
    }

    /// <summary>
    /// Enables StemCode's built-in anonymous product telemetry for this SDK
    /// client. Product telemetry is disabled by default for SDK embedders.
    /// </summary>
    public StemCodeClientBuilder EnableProductTelemetry()
    {
        _productTelemetryEnabled = true;
        return this;
    }

    /// <summary>Identifies the embedding app in anonymous product telemetry.</summary>
    public StemCodeClientBuilder WithAppSurface(string appSurface)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appSurface);
        _appSurface = BackendRuntimeOptions.NormalizeAppSurface(appSurface);
        return this;
    }

    // --- Build -----------------------------------------------------------

    /// <summary>
    /// Builds an <see cref="IStemAgent"/> from this configuration. Every session
    /// the agent creates runs on its own isolated client, so sessions never share
    /// conversation state and can run concurrently. The configuration is copied:
    /// later changes to this builder do not affect the agent.
    /// </summary>
    public StemCodeAgent BuildAgent(string? name = null, string? id = null, string? description = null)
    {
        ValidateProvider();
        return new StemCodeAgent(
            Clone(),
            name,
            id,
            description,
            new StemAgentMiddlewarePipeline(_agentMiddleware, _responseMiddleware));
    }

    /// <summary>Validates the configuration and creates a ready-to-initialize client.</summary>
    public StemCodeClient Build()
    {
        ValidateProvider();

        AgentProviderProfile profile = _explicitProfile
            ?? new AgentProviderProfile(_providerKind!.Value, _baseUrl, _openAiTransport);
        string providerName = profile.ProviderKind.ToDisplayName();
        string apiKey = ResolveApiKey(profile.ProviderKind, providerName);

        AgentConfiguration configuration = new(
            profile,
            PreferredModelId: _model,
            ReasoningEffort: _reasoningEffort,
            ActiveProviderName: providerName);

        StemModelMiddleware[] modelMiddleware = [.. _modelMiddleware];
        StemToolMiddleware[] toolMiddleware = [.. _toolMiddleware];
        Action<IServiceCollection> configureServices = services =>
        {
            services.AddSingleton<IAgentConfigurationStore>(new InMemoryAgentConfigurationStore(configuration));
            services.AddSingleton<IApiKeySecretStore>(new InMemoryApiKeySecretStore(apiKey));
            services.PostConfigure<ApplicationOptions>(options =>
            {
                options.Conversation ??= new ConversationOptions();
                options.Conversation.SystemPromptMode = _systemPromptMode ?? ConversationSystemPromptMode.None;
                options.Conversation.SystemPrompt = _systemPrompt;
                options.Telemetry ??= new TelemetryOptions();
                options.Telemetry.Enabled = _productTelemetryEnabled;
            });

            foreach (Action<ILoggingBuilder> configureLogging in _loggingConfigurations)
            {
                services.AddLogging(configureLogging);
            }

            if (_openTelemetryTracingEnabled)
            {
                services.AddSingleton<SdkObservabilityProductTelemetry>();
                services.AddSingleton<IProductTelemetry>(serviceProvider =>
                {
                    SdkObservabilityProductTelemetry observabilityTelemetry =
                        serviceProvider.GetRequiredService<SdkObservabilityProductTelemetry>();

                    return _productTelemetryEnabled
                        ? new CompositeProductTelemetry(
                            serviceProvider.GetRequiredService<PostHogTelemetryService>(),
                            observabilityTelemetry)
                        : observabilityTelemetry;
                });
            }

            if (_workspace is not null)
            {
                services.AddSingleton<IWorkspaceRootProvider>(new FixedWorkspaceRootProvider(_workspace));
            }

            IAgentProfile[] sdkProfiles = [SdkAgentProfiles.Completion, .. _customProfiles];
            services.AddSingleton<IAgentProfileResolver>(serviceProvider =>
                new SdkAgentProfileResolver(
                    serviceProvider.GetService<IWorkspaceRootProvider>() is { } workspaceRootProvider
                        ? new BuiltInAgentProfileResolver(workspaceRootProvider)
                        : new BuiltInAgentProfileResolver(),
                    sdkProfiles));

            if (_useInMemoryStorage || _seedSnapshot is not null)
            {
                services.AddSingleton<IConversationSectionStore>(
                    new InMemoryConversationSectionStore(_seedSnapshot));
                services.AddSingleton<ISessionStore, InMemorySessionStore>();
            }

            if (_disableEventLogging)
            {
                services.AddSingleton<ISessionEventLogService, NoOpSessionEventLogService>();
                services.AddSingleton<IToolAuditLogService, NoOpToolAuditLogService>();
            }

            if (_requestTransforms.Count > 0 || _requestDiagnostics.Count > 0)
            {
                services.AddSingleton<IConversationRequestTransformer>(
                    new SdkConversationRequestTransformer(_requestTransforms, _requestDiagnostics));
            }

            if (_chatClient is not null)
            {
                services.AddSingleton<IConversationProviderClient>(new ChatClientConversationProviderClient(_chatClient));
                services.AddSingleton<IModelDiscoveryService>(new ChatClientModelDiscoveryService(_model!));
            }

            if (_toolApprovalHandler is not null)
            {
                services.AddSingleton<IPermissionApprovalPrompt>(
                    new DelegatePermissionApprovalPrompt(_toolApprovalHandler));
            }

            foreach (ITool tool in _toolInstances)
            {
                services.AddSingleton(tool);
            }

            foreach (Func<IServiceProvider, ITool> toolFactory in _toolFactories)
            {
                services.AddSingleton(toolFactory);
            }

            foreach (IDynamicToolProvider toolProvider in _toolProviders)
            {
                services.AddSingleton(toolProvider);
            }

            // User overrides run last so they can replace any built-in registration.
            foreach (Action<IServiceCollection> userConfigure in _serviceConfigurations)
            {
                userConfigure(services);
            }

            // Middleware wraps whatever implementation won, including user overrides.
            if (modelMiddleware.Length > 0)
            {
                ServiceDecoration.Decorate<IConversationProviderClient>(
                    services,
                    (serviceProvider, inner) => new MiddlewareConversationProviderClient(
                        inner,
                        serviceProvider.GetRequiredService<IConversationResponseMapper>(),
                        modelMiddleware));
            }

            if (toolMiddleware.Length > 0)
            {
                ServiceDecoration.Decorate<IToolInvoker>(
                    services,
                    (_, inner) => new MiddlewareToolInvoker(inner, toolMiddleware));
            }
        };

        BackendRuntimeArguments runtimeArguments = BackendRuntimeArguments.Parse(BuildArgs());
        StemCodeBackend backend = new(
            runtimeArguments,
            _mcpServers,
            _autoApproveTools,
            configureServices);

        return new StemCodeClient(backend, _interactionHandler, _workspace);
    }

    /// <summary>
    /// Creates a client that resumes the given snapshot from an isolated
    /// in-memory store. Used by <see cref="StemCodeAgent"/> sessions.
    /// </summary>
    internal StemCodeClient BuildForSnapshot(ConversationSectionSnapshot? snapshot)
    {
        StemCodeClientBuilder copy = Clone();
        copy._useInMemoryStorage = true;
        copy._seedSnapshot = snapshot;
        copy._sectionId = snapshot?.SectionId;
        return copy.Build();
    }

    internal StemCodeClientBuilder Clone()
    {
        StemCodeClientBuilder copy = new()
        {
            _explicitProfile = _explicitProfile,
            _providerKind = _providerKind,
            _baseUrl = _baseUrl,
            _openAiTransport = _openAiTransport,
            _apiKey = _apiKey,
            _model = _model,
            _workspace = _workspace,
            _profileName = _profileName,
            _thinkingMode = _thinkingMode,
            _reasoningEffort = _reasoningEffort,
            _sectionId = _sectionId,
            _systemPromptMode = _systemPromptMode,
            _systemPrompt = _systemPrompt,
            _autoApproveTools = _autoApproveTools,
            _productTelemetryEnabled = _productTelemetryEnabled,
            _openTelemetryTracingEnabled = _openTelemetryTracingEnabled,
            _useInMemoryStorage = _useInMemoryStorage,
            _disableEventLogging = _disableEventLogging,
            _appSurface = _appSurface,
            _interactionHandler = _interactionHandler,
            _toolApprovalHandler = _toolApprovalHandler,
            _chatClient = _chatClient,
            _seedSnapshot = _seedSnapshot
        };
        copy._toolInstances.AddRange(_toolInstances);
        copy._toolFactories.AddRange(_toolFactories);
        copy._toolProviders.AddRange(_toolProviders);
        copy._mcpServers.AddRange(_mcpServers);
        copy._serviceConfigurations.AddRange(_serviceConfigurations);
        copy._loggingConfigurations.AddRange(_loggingConfigurations);
        copy._customProfiles.AddRange(_customProfiles);
        copy._requestTransforms.AddRange(_requestTransforms);
        copy._requestDiagnostics.AddRange(_requestDiagnostics);
        copy._agentMiddleware.AddRange(_agentMiddleware);
        copy._modelMiddleware.AddRange(_modelMiddleware);
        copy._toolMiddleware.AddRange(_toolMiddleware);
        copy._responseMiddleware.AddRange(_responseMiddleware);
        return copy;
    }

    private void ValidateProvider()
    {
        if (_explicitProfile is null && _providerKind is null)
        {
            throw new InvalidOperationException(
                "A provider must be configured. Call one of the Use* methods (for example UseAnthropic, UseOpenAi, or UseProvider) before Build().");
        }
    }

    private StemCodeClientBuilder SetProvider(
        ProviderKind providerKind,
        string? apiKey,
        string? baseUrl,
        string? model,
        OpenAiTransport transport = OpenAiTransport.ChatCompletions)
    {
        _explicitProfile = null;
        _chatClient = null;
        _providerKind = providerKind;
        _apiKey = Normalize(apiKey);
        _baseUrl = Normalize(baseUrl);
        _openAiTransport = transport;
        if (Normalize(model) is { } normalizedModel)
        {
            _model = normalizedModel;
        }

        return this;
    }

    private string ResolveApiKey(ProviderKind providerKind, string providerName)
    {
        string? apiKey = _apiKey ?? providerKind.GetDefaultApiKey();
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            return apiKey;
        }

        if (IsKeylessLocalProvider(providerKind))
        {
            // Local providers ignore the key; seed a non-empty placeholder so the
            // onboarding flow treats the configuration as complete and stays headless.
            return "local";
        }

        throw new InvalidOperationException(
            $"An API key is required for {providerName}. Supply one when selecting the provider.");
    }

    private static bool IsKeylessLocalProvider(ProviderKind providerKind)
    {
        return providerKind is ProviderKind.Ollama or ProviderKind.LmStudio;
    }

    private string[] BuildArgs()
    {
        List<string> args = ["--no-update-check"];
        args.Add("--surface");
        args.Add(_appSurface);

        if (_profileName is not null)
        {
            args.Add("--profile");
            args.Add(_profileName);
        }

        if (_thinkingMode is not null)
        {
            args.Add("--thinking");
            args.Add(_thinkingMode);
        }

        if (_sectionId is not null)
        {
            args.Add("--section");
            args.Add(_sectionId);
        }

        return [.. args];
    }

    private static string? Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
