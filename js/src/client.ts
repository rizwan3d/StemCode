import { EventEmitter } from "events";
import { ensureLoaded, invoke, register, track, unregister, withSignal } from "./host";
import type {
  AgentProfile,
  Attachment,
  LogEntry,
  McpServerConfiguration,
  ModelPayload,
  OpenAiTransport,
  PermissionApprovalChoice,
  PreparedRequestMetadata,
  ProviderRequest,
  ReasoningEffort,
  Span,
  StemCodeCommandResult,
  StemCodeEvents,
  StemCodeProvider,
  StemCodeSession,
  StemCodeToolCall,
  StemCodeToolInvocationResult,
  StemCodeTurnResult,
  StemRequest,
  StemResponse,
  ToolApprovalRequest,
} from "./models";
import { DynamicToolProvider, Tool, ToolResult } from "./tools";
import type { StemAgent, StemSession } from "./agents";

type MaybePromise<T> = T | Promise<T>;

/** Calls recorded by the builder and replayed in order on the .NET builder. */
export interface BuilderCall {
  m: string;
  a?: Record<string, unknown>;
}

/** Legacy options accepted by `new StemCodeClient({...})`. Prefer `StemCodeClient.builder()`. */
export interface StemCodeClientOptions {
  provider: StemCodeProvider;
  apiKey?: string;
  model?: string;
  baseUrl?: string;
  workspace?: string;
  profile?: string;
  useBuildTool?: boolean;
  thinkingMode?: string;
  sectionId?: string;
  systemPrompt?: string;
  useStemCodeSystemPrompt?: boolean;
  autoApproveTools?: boolean;
  enableProductTelemetry?: boolean;
  enableOpenTelemetryTracing?: boolean;
  runtimePath?: string;
}

export interface RunCallOptions {
  /** Cancels the call. */
  signal?: AbortSignal;
}

// --- Events -----------------------------------------------------------------

/** Event subscription shared by clients and agents. */
export class StemEventSource extends EventEmitter {
  /** @internal */
  public readonly eventCallbackId: string = register((kind, args) => {
    this.emit(kind, args);
  });

  public override on<EventName extends keyof StemCodeEvents>(
    eventName: EventName,
    listener: (...args: StemCodeEvents[EventName]) => void,
  ): this {
    return super.on(eventName, listener as (...args: any[]) => void);
  }

  public override once<EventName extends keyof StemCodeEvents>(
    eventName: EventName,
    listener: (...args: StemCodeEvents[EventName]) => void,
  ): this {
    return super.once(eventName, listener as (...args: any[]) => void);
  }

  public override off<EventName extends keyof StemCodeEvents>(
    eventName: EventName,
    listener: (...args: StemCodeEvents[EventName]) => void,
  ): this {
    return super.off(eventName, listener as (...args: any[]) => void);
  }
}

// --- Client -----------------------------------------------------------------

/** A single conversation with the StemCode agent. */
export class StemCodeClient extends StemEventSource {
  private clientHandle?: Promise<string>;
  private readonly calls: BuilderCall[];
  private readonly runtimePath?: string;
  private readonly ready?: Promise<unknown>;

  public constructor(options: StemCodeClientOptions | { calls: BuilderCall[]; runtimePath?: string; ready?: Promise<unknown> }) {
    super();
    if ("calls" in options) {
      this.calls = options.calls;
      this.runtimePath = options.runtimePath;
      this.ready = options.ready;
    } else {
      this.calls = optionsToCalls(options);
      this.runtimePath = options.runtimePath;
    }
  }

  public static builder(runtimePath?: string): StemCodeClientBuilder {
    return new StemCodeClientBuilder(runtimePath);
  }

  public static create(options: StemCodeClientOptions): StemCodeClient {
    return new StemCodeClient(options);
  }

  public async initialize(options: RunCallOptions = {}): Promise<StemCodeSession> {
    const client = await this.ensureCreated();
    return withSignal(options.signal, (cancel) => invoke("client.initialize", { client, cancel }));
  }

  public async runTurn(prompt: string, options: RunCallOptions & { attachments?: Attachment[] } = {}): Promise<StemCodeTurnResult> {
    const client = await this.ensureCreated();
    return withSignal(options.signal, (cancel) =>
      invoke("client.runTurn", { client, prompt, attachments: options.attachments ?? [], cancel }),
    );
  }

  public async runCommand(commandText: string, options: RunCallOptions = {}): Promise<StemCodeCommandResult> {
    const client = await this.ensureCreated();
    return withSignal(options.signal, (cancel) => invoke("client.runCommand", { client, commandText, cancel }));
  }

  public async dispose(): Promise<void> {
    if (!this.clientHandle) {
      return;
    }
    const client = await this.clientHandle;
    this.clientHandle = undefined;
    await invoke("client.dispose", { client });
    unregister(this.eventCallbackId);
  }

  private ensureCreated(): Promise<string> {
    this.clientHandle ??= ensureLoaded(this.runtimePath)
      .then(() => this.ready)
      .then(() => invoke<string>("client.create", { spec: { calls: this.calls }, eventCallback: this.eventCallbackId }))
      .then((handle) => {
        track(this, handle);
        return handle;
      });
    this.clientHandle.catch(() => {
      this.clientHandle = undefined;
    });
    return this.clientHandle;
  }
}

/** Creates a client and initializes it. */
export async function createStemCodeClient(options: StemCodeClientOptions): Promise<StemCodeClient> {
  const client = new StemCodeClient(options);
  await client.initialize();
  return client;
}

// --- Builder ----------------------------------------------------------------

/**
 * Fluent builder mirroring `StemCode.Sdk.StemCodeClientBuilder`. Calls are
 * recorded and replayed in order on the .NET builder, so the semantics match
 * the .NET SDK.
 */
export class StemCodeClientBuilder {
  private readonly calls: BuilderCall[] = [];
  private readonly pending: Array<Promise<void>> = [];

  public constructor(private readonly runtimePath?: string) {}

  private add(m: string, a?: Record<string, unknown>): this {
    this.calls.push(a ? { m, a } : { m });
    return this;
  }

  // Providers
  public useAnthropic(apiKey: string, model?: string): this {
    return this.add("UseAnthropic", { apiKey, model });
  }

  public useOpenAi(apiKey: string, model?: string, transport: OpenAiTransport = "chatCompletions"): this {
    return this.add("UseOpenAi", { apiKey, model, transport });
  }

  public useGoogleAiStudio(apiKey: string, model?: string): this {
    return this.add("UseGoogleAiStudio", { apiKey, model });
  }

  public useOpenRouter(apiKey: string, model?: string): this {
    return this.add("UseOpenRouter", { apiKey, model });
  }

  public useDeepSeek(apiKey: string, model?: string): this {
    return this.add("UseDeepSeek", { apiKey, model });
  }

  public useGroq(apiKey: string, model?: string): this {
    return this.add("UseGroq", { apiKey, model });
  }

  public useCerebras(apiKey: string, model?: string): this {
    return this.add("UseCerebras", { apiKey, model });
  }

  public useOllama(baseUrl?: string, model?: string): this {
    return this.add("UseOllama", { baseUrl, model });
  }

  public useLmStudio(baseUrl?: string, model?: string): this {
    return this.add("UseLmStudio", { baseUrl, model });
  }

  public useOpenAiCompatible(baseUrl: string, apiKey: string, model?: string): this {
    return this.add("UseOpenAiCompatible", { baseUrl, apiKey, model });
  }

  /** Uses an explicit provider profile (`providerKind` such as `openai`, `anthropic`, `ollamaCloud`). */
  public useProvider(options: {
    providerKind: string;
    baseUrl?: string;
    apiKey?: string;
    model?: string;
    openAiTransport?: OpenAiTransport;
  }): this {
    return this.add("UseProvider", { ...options });
  }

  /** Sends every model call to `handler` instead of a built-in provider (the `IChatClient` interop). */
  public useChatClient(handler: ChatClientHandler, modelId?: string): this {
    const callback = register((_kind, args) => handler(args as ChatRequest));
    return this.add("UseChatClient", { callback, modelId });
  }

  // Agent configuration
  public withModel(modelId: string): this {
    return this.add("WithModel", { modelId });
  }

  public withWorkspace(path: string): this {
    return this.add("WithWorkspace", { path });
  }

  public withProfile(name: string): this {
    return this.add("WithProfile", { name });
  }

  public useProfile(profile: AgentProfile): this {
    return this.add("UseProfile", { profile: { ...profile } });
  }

  public withoutProfile(): this {
    return this.add("WithoutProfile");
  }

  public withoutTools(): this {
    return this.add("WithoutTools");
  }

  public useBuildTool(): this {
    return this.add("UseBuildTool");
  }

  public withThinkingMode(mode: string): this {
    return this.add("WithThinkingMode", { mode });
  }

  public withThinkingEnabled(enabled: boolean): this {
    return this.add("WithThinkingEnabled", { enabled });
  }

  public withReasoningEffort(effort: ReasoningEffort): this {
    return this.add("WithReasoningEffort", { effort });
  }

  public withSystemPrompt(prompt: string): this {
    return this.add("WithSystemPrompt", { prompt });
  }

  public withExactSystemPrompt(prompt: string): this {
    return this.add("WithExactSystemPrompt", { prompt });
  }

  public useStemCodeSystemPrompt(): this {
    return this.add("UseStemCodeSystemPrompt");
  }

  public withoutSystemPrompt(): this {
    return this.add("WithoutSystemPrompt");
  }

  public autoApproveTools(): this {
    return this.add("AutoApproveTools");
  }

  // Session and persistence
  public resumeSession(sectionId: string): this {
    return this.add("ResumeSession", { sectionId });
  }

  public useInMemoryStorage(): this {
    return this.add("UseInMemoryStorage");
  }

  public disableConversationPersistence(): this {
    return this.add("DisableConversationPersistence");
  }

  public disableEventLogging(): this {
    return this.add("DisableEventLogging");
  }

  // Extensibility
  /** Rewrites the final provider request: change it in place or return a new one. */
  public configureRequest(transform: (request: ProviderRequest) => MaybePromise<ProviderRequest | void>): this {
    const callback = register(async (_kind, args) => {
      const request = args.request as ProviderRequest;
      return (await transform(request)) ?? request;
    });
    return this.add("ConfigureRequest", { callback });
  }

  public onRequestPrepared(callback: (metadata: PreparedRequestMetadata) => void): this {
    return this.add("OnRequestPrepared", { callback: register((_kind, args) => callback(args)) });
  }

  public addTool(tool: Tool): this {
    return this.add("AddTool", { tool: tool.toSpec() });
  }

  public addToolProvider(provider: DynamicToolProvider): this {
    const call: BuilderCall = { m: "AddToolProvider", a: {} };
    this.calls.push(call);
    this.pending.push(
      provider.ensureHandle().then((handle) => {
        call.a = { provider: handle };
      }),
    );
    return this;
  }

  public addMcpServer(server: McpServerConfiguration): this {
    return this.add("AddMcpServer", { server: { ...server } });
  }

  public useInteractionHandler(handler: InteractionHandler): this {
    const callback = register((_kind, args) =>
      args.type === "selection" ? handler.provideSelection(args as SelectionPrompt) : handler.provideText(args as TextPrompt),
    );
    return this.add("UseInteractionHandler", { callback });
  }

  public useToolApproval(handler: (request: ToolApprovalRequest) => MaybePromise<PermissionApprovalChoice | boolean>): this {
    return this.add("UseToolApproval", { callback: register((_kind, args) => handler(args)) });
  }

  // Middleware
  public useAgentMiddleware(middleware: AgentMiddleware): this {
    return this.add("UseAgentMiddleware", { callback: agentMiddlewareCallback(middleware) });
  }

  public useModelMiddleware(middleware: ModelMiddleware): this {
    return this.add("UseModelMiddleware", { callback: modelMiddlewareCallback(middleware) });
  }

  public useToolMiddleware(middleware: ToolMiddleware): this {
    return this.add("UseToolMiddleware", { callback: toolMiddlewareCallback(middleware) });
  }

  public useResponseMiddleware(middleware: ResponseMiddleware): this {
    return this.add("UseResponseMiddleware", { callback: responseMiddlewareCallback(middleware) });
  }

  // Observability
  /** Forwards SDK log entries at `minimumLevel` or above (trace, debug, information, warning, error, critical). */
  public withLogging(callback: (entry: LogEntry) => void, minimumLevel = "information"): this {
    return this.add("WithLogging", { callback: register((_kind, args) => callback(args)), minimumLevel });
  }

  /** Emits spans on the `StemCode.Sdk` activity source; `onSpan` receives each finished span. */
  public withOpenTelemetryTracing(onSpan?: (span: Span) => void): this {
    return this.add("WithOpenTelemetryTracing", {
      callback: onSpan ? register((_kind, args) => onSpan(args)) : undefined,
    });
  }

  public enableProductTelemetry(): this {
    return this.add("EnableProductTelemetry");
  }

  public withAppSurface(appSurface: string): this {
    return this.add("WithAppSurface", { appSurface });
  }

  // Construction
  /** Creates a client. The .NET client is created on first use. */
  public build(): StemCodeClient {
    return new StemCodeClient({ calls: [...this.calls], runtimePath: this.runtimePath, ready: Promise.all(this.pending) });
  }

  /** Builds an agent: every session runs on its own isolated client. */
  public async buildAgent(options: { name?: string; id?: string; description?: string } = {}): Promise<StemAgent> {
    await ensureLoaded(this.runtimePath);
    await Promise.all(this.pending);
    const { StemAgent } = await import("./agents");
    return StemAgent.build({ calls: [...this.calls] }, options);
  }
}

function optionsToCalls(options: StemCodeClientOptions): BuilderCall[] {
  const calls: BuilderCall[] = [];
  const provider = options.provider.toLowerCase().replace(/[-_]/g, "");
  const key = options.apiKey;
  const requireKey = (): string => {
    if (!key) {
      throw new Error(`An apiKey is required for provider '${options.provider}'.`);
    }
    return key;
  };
  const model = options.model;

  switch (provider) {
    case "anthropic":
      calls.push({ m: "UseAnthropic", a: { apiKey: requireKey(), model } });
      break;
    case "openai":
      calls.push({ m: "UseOpenAi", a: { apiKey: requireKey(), model } });
      break;
    case "googleaistudio":
      calls.push({ m: "UseGoogleAiStudio", a: { apiKey: requireKey(), model } });
      break;
    case "openrouter":
      calls.push({ m: "UseOpenRouter", a: { apiKey: requireKey(), model } });
      break;
    case "deepseek":
      calls.push({ m: "UseDeepSeek", a: { apiKey: requireKey(), model } });
      break;
    case "groq":
      calls.push({ m: "UseGroq", a: { apiKey: requireKey(), model } });
      break;
    case "cerebras":
      calls.push({ m: "UseCerebras", a: { apiKey: requireKey(), model } });
      break;
    case "ollama":
      calls.push({ m: "UseOllama", a: { baseUrl: options.baseUrl, model } });
      break;
    case "lmstudio":
      calls.push({ m: "UseLmStudio", a: { baseUrl: options.baseUrl, model } });
      break;
    case "openaicompatible":
      if (!options.baseUrl) {
        throw new Error("A baseUrl is required for provider 'openai-compatible'.");
      }
      calls.push({ m: "UseOpenAiCompatible", a: { baseUrl: options.baseUrl, apiKey: requireKey(), model } });
      break;
    default:
      throw new Error(`Unsupported provider '${options.provider}'.`);
  }

  if (options.workspace) calls.push({ m: "WithWorkspace", a: { path: options.workspace } });
  if (options.profile) calls.push({ m: "WithProfile", a: { name: options.profile } });
  if (options.useBuildTool) calls.push({ m: "UseBuildTool" });
  if (options.thinkingMode) calls.push({ m: "WithThinkingMode", a: { mode: options.thinkingMode } });
  if (options.sectionId) calls.push({ m: "ResumeSession", a: { sectionId: options.sectionId } });
  if (options.systemPrompt) {
    calls.push({ m: "WithSystemPrompt", a: { prompt: options.systemPrompt } });
  } else if (options.useStemCodeSystemPrompt) {
    calls.push({ m: "UseStemCodeSystemPrompt" });
  }
  if (options.autoApproveTools) calls.push({ m: "AutoApproveTools" });
  if (options.enableProductTelemetry) calls.push({ m: "EnableProductTelemetry" });
  if (options.enableOpenTelemetryTracing) calls.push({ m: "WithOpenTelemetryTracing" });
  return calls;
}

// --- Chat client interop ----------------------------------------------------

export interface ChatMessage {
  role: string;
  text: string;
  reasoning?: string | null;
  /** Calls the assistant made. */
  toolCalls: Array<{ id: string; name: string; arguments: Record<string, unknown> }>;
  /** Results sent back to the model. */
  toolResults: Array<{ callId: string; result: string | null }>;
  attachments: Array<{ name?: string; mediaType: string; contentBase64: string }>;
}

/** One model call routed to a `useChatClient` handler. */
export interface ChatRequest {
  modelId?: string | null;
  messages: ChatMessage[];
  tools: Array<{ name: string; description: string; schema: object }>;
  reasoningEffort?: string | null;
}

/** A model answer: text and/or tool calls. */
export interface ChatResponse {
  text?: string | null;
  reasoning?: string | null;
  toolCalls?: Array<{ id?: string; name: string; arguments?: Record<string, unknown> }>;
  usage?: { inputTokens?: number; outputTokens?: number; totalTokens?: number; cachedInputTokens?: number };
}

export type ChatClientHandler = (request: ChatRequest) => MaybePromise<ChatResponse | string>;

// --- Interaction handler ----------------------------------------------------

export interface SelectionPrompt {
  title: string;
  description?: string | null;
  options: Array<{ label: string; description?: string | null; section?: string | null; value?: string | null }>;
  defaultIndex: number;
  allowCancellation: boolean;
}

export interface TextPrompt {
  label: string;
  description?: string | null;
  defaultValue?: string | null;
  allowCancellation: boolean;
  isSecret: boolean;
}

/** Answers interactive prompts. Return an option index (`-1` cancels) or text (`null` cancels). */
export interface InteractionHandler {
  provideSelection(prompt: SelectionPrompt): MaybePromise<number>;
  provideText(prompt: TextPrompt): MaybePromise<string | null>;
}

// --- Middleware -------------------------------------------------------------

export interface AgentInfo {
  id: string;
  name: string;
  description?: string | null;
}

/** One agent run as it flows through agent and response middleware. */
export interface AgentRunContext {
  agent: AgentInfo;
  request: StemRequest;
  session: StemSession | null;
  /** Values shared between middleware for this run. */
  items: Record<string, unknown>;
}

/** One model call. Change `request` in place before calling `next`. */
export interface ModelCallContext {
  request: ProviderRequest;
}

/** One tool call as it flows through tool middleware. */
export interface ToolCallContext {
  toolCall: StemCodeToolCall;
  sessionId: string;
  executionPhase: string;
  allowedToolNames: string[];
  /** Returns a permission-denied result to use instead of running the tool. */
  deny(reason: string): ToolDenial;
}

export interface ToolDenial {
  deny: string;
}

export type AgentMiddleware = (
  context: AgentRunContext,
  next: (context?: AgentRunContext) => Promise<StemResponse>,
) => MaybePromise<StemResponse | string>;
export type ModelMiddleware = (
  context: ModelCallContext,
  next: (context?: ModelCallContext) => Promise<ModelPayload>,
) => MaybePromise<ModelPayload | string>;
export type ToolMiddleware = (
  context: ToolCallContext,
  next: (context?: ToolCallContext) => Promise<StemCodeToolInvocationResult>,
) => MaybePromise<StemCodeToolInvocationResult | ToolResult | ToolDenial>;
export type ResponseMiddleware = (context: AgentRunContext, response: StemResponse) => MaybePromise<StemResponse | string>;

async function runContext(args: any): Promise<AgentRunContext> {
  const { StemSession } = await import("./agents");
  return {
    agent: args.agent,
    request: args.request,
    session: args.session ? StemSession.fromJson(args.session, false) : null,
    items: { ...(args.items ?? {}) },
  };
}

/** @internal */
export function agentMiddlewareCallback(middleware: AgentMiddleware): string {
  return register(async (_kind, args) => {
    const context = await runContext(args);
    const next = (ctx?: AgentRunContext): Promise<StemResponse> => {
      const current = ctx ?? context;
      return invoke("next", {
        token: args.next,
        args: { request: current.request, session: current.session?.handle ?? null, items: current.items },
      });
    };
    const response = await middleware(context, next);
    return { response, items: context.items };
  });
}

/** @internal */
export function responseMiddlewareCallback(middleware: ResponseMiddleware): string {
  return register(async (_kind, args) => middleware(await runContext(args), args.response));
}

function modelMiddlewareCallback(middleware: ModelMiddleware): string {
  return register(async (_kind, args) => {
    const context: ModelCallContext = { request: args.request };
    const next = (ctx?: ModelCallContext): Promise<ModelPayload> =>
      invoke("next", { token: args.next, args: { request: (ctx ?? context).request } });
    return middleware(context, next);
  });
}

function toolMiddlewareCallback(middleware: ToolMiddleware): string {
  return register(async (_kind, args) => {
    const context: ToolCallContext = {
      toolCall: args.toolCall,
      sessionId: args.sessionId,
      executionPhase: args.executionPhase,
      allowedToolNames: args.allowedToolNames ?? [],
      deny: (reason: string) => ({ deny: reason }),
    };
    const next = (ctx?: ToolCallContext): Promise<StemCodeToolInvocationResult> =>
      invoke("next", { token: args.next, args: { toolCall: (ctx ?? context).toolCall } });
    const result = await middleware(context, next);
    if (result instanceof ToolResult) {
      return { toolCallId: context.toolCall.id, toolName: context.toolCall.name, ...result.toJSON() };
    }
    return result;
  });
}

