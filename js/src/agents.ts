import {
  agentMiddlewareCallback,
  responseMiddlewareCallback,
  StemEventSource,
  type AgentMiddleware,
  type BuilderCall,
  type ResponseMiddleware,
  type RunCallOptions,
} from "./client";
import { invoke, register, track, unregister, withSignal } from "./host";
import type {
  Attachment,
  StemCodeSession,
  StemRequest,
  StemResponse,
  StemRunOptions,
  StemTypedResponse,
} from "./models";
import { parseJsonAnswer } from "./structured";

interface SessionJson {
  handle: string;
  id: string;
  agentId: string;
  metadata: Record<string, string>;
  isDisposed: boolean;
  turnCount?: number;
  info?: StemCodeSession | null;
  state?: string | null;
}

/**
 * One independent conversation with an agent. Runs on the same session execute
 * one after another; runs on different sessions execute concurrently.
 */
export class StemSession {
  private data: SessionJson;

  private constructor(data: SessionJson, owned: boolean) {
    this.data = data;
    if (owned) {
      track(this, data.handle);
    }
  }

  /** @internal */
  public static fromJson(data: SessionJson, owned = true): StemSession {
    return new StemSession(data, owned);
  }

  /** @internal */
  public get handle(): string {
    return this.data.handle;
  }

  public get id(): string {
    return this.data.id;
  }

  public get agentId(): string {
    return this.data.agentId;
  }

  /** A copy of the session metadata. Change it with {@link setMetadata}. */
  public get metadata(): Record<string, string> {
    return { ...this.data.metadata };
  }

  /** Number of turns, for sessions of agents built with `buildAgent`. */
  public get turnCount(): number | undefined {
    return this.data.turnCount;
  }

  /** Details of the underlying client session, once it has run. */
  public get info(): StemCodeSession | null | undefined {
    return this.data.info;
  }

  /** State string of a custom-agent session. */
  public get state(): string | null | undefined {
    return this.data.state;
  }

  public get isDisposed(): boolean {
    return this.data.isDisposed;
  }

  public async refresh(): Promise<this> {
    this.data = await invoke("session.get", { session: this.handle });
    return this;
  }

  /** Sets (or with `null` removes) a metadata value that travels with the session. */
  public async setMetadata(key: string, value: string | null): Promise<void> {
    this.data = await invoke("session.setMetadata", { session: this.handle, key, value });
  }

  public async dispose(): Promise<void> {
    await invoke("session.dispose", { session: this.handle });
    this.data = { ...this.data, isDisposed: true };
  }
}

export interface AgentRunOptions extends RunCallOptions {
  session?: StemSession | null;
  options?: StemRunOptions;
  attachments?: Attachment[];
}

/**
 * An agent: anything that answers a {@link StemRequest}. Build one with
 * `StemCodeClient.builder()...buildAgent()`, or extend {@link StemAgentBase}.
 */
export class StemAgent extends StemEventSource {
  protected info: { handle?: string; id?: string | null; name?: string | null; description?: string | null };
  /** @internal */
  public keepAlive?: unknown;

  protected constructor(info: { handle?: string; id?: string | null; name?: string | null; description?: string | null }) {
    super();
    this.info = info;
    if (info.handle) {
      track(this, info.handle);
    }
  }

  /** @internal */
  public static async build(
    spec: { calls: BuilderCall[] },
    options: { name?: string; id?: string; description?: string },
  ): Promise<StemAgent> {
    const agent = new StemAgent({});
    agent.info = await invoke("agent.build", { spec, ...options, eventCallback: agent.eventCallbackId });
    track(agent, agent.info.handle);
    return agent;
  }

  /** @internal */
  public async agentHandle(): Promise<string> {
    if (!this.info.handle) {
      throw new Error("The agent has no handle.");
    }
    return this.info.handle;
  }

  public get id(): string {
    return this.info.id ?? "";
  }

  public get name(): string {
    return this.info.name ?? "";
  }

  public get description(): string | null | undefined {
    return this.info.description;
  }

  // Sessions
  public async createSession(options: RunCallOptions = {}): Promise<StemSession> {
    const agent = await this.agentHandle();
    return StemSession.fromJson(await withSignal(options.signal, (cancel) => invoke("agent.createSession", { agent, cancel })));
  }

  /** Exports a session (conversation and metadata) to a portable JSON string. */
  public async serializeSession(session: StemSession): Promise<string> {
    return invoke("agent.serializeSession", { agent: await this.agentHandle(), session: session.handle });
  }

  public async deserializeSession(serializedSession: string): Promise<StemSession> {
    return StemSession.fromJson(await invoke("agent.deserializeSession", { agent: await this.agentHandle(), serializedSession }));
  }

  /** Copies a session under a new id. Runs on the copy never affect the original. */
  public async cloneSession(session: StemSession): Promise<StemSession> {
    return StemSession.fromJson(await invoke("agent.cloneSession", { agent: await this.agentHandle(), session: session.handle }));
  }

  public async saveSession(session: StemSession, store: StemSessionStore): Promise<void> {
    await invoke("agent.saveSession", {
      agent: await this.agentHandle(),
      session: session.handle,
      store: await store.ensureHandle(),
    });
  }

  public async loadSession(sessionId: string, store: StemSessionStore): Promise<StemSession | null> {
    const data = await invoke<SessionJson | null>("agent.loadSession", {
      agent: await this.agentHandle(),
      sessionId,
      store: await store.ensureHandle(),
    });
    return data ? StemSession.fromJson(data) : null;
  }

  // Runs
  /** Runs one request. Without `session` the run uses a temporary session. */
  public async run(request: StemRequest | string, options: AgentRunOptions = {}): Promise<StemResponse> {
    const normalized: StemRequest =
      typeof request === "string"
        ? { prompt: request, attachments: options.attachments, options: options.options }
        : { ...request, options: options.options ?? request.options };

    const onText = normalized.options?.onAssistantText;
    const streamCallback = onText ? register((_kind, args) => onText(args.text)) : undefined;
    const { onAssistantText: _ignored, ...runOptions } = normalized.options ?? {};
    const agent = await this.agentHandle();

    try {
      const response = await withSignal(options.signal, (cancel) =>
        invoke<StemResponse>("agent.run", {
          agent,
          request: { ...normalized, attachments: normalized.attachments ?? [], options: normalized.options ? runOptions : undefined },
          session: options.session?.handle,
          streamCallback,
          cancel,
        }),
      );
      if (options.session) {
        await options.session.refresh();
      }
      return response;
    } finally {
      unregister(streamCallback);
    }
  }

  /**
   * Runs a request whose answer must match `schema` (a JSON Schema). The answer
   * is validated and the model is asked to fix answers that do not match (up to
   * `maxStructuredOutputAttempts`), then parsed as JSON. Pass `parse` to
   * validate or convert the value (for example a zod schema's `parse`).
   * Throws `StemStructuredOutputError` when the answer still does not match.
   */
  public async runTyped<T = unknown>(
    request: StemRequest | string,
    schema: object,
    options: AgentRunOptions & { parse?: (value: unknown) => T } = {},
  ): Promise<StemTypedResponse<T>> {
    const base: StemRequest = typeof request === "string" ? { prompt: request } : request;
    const runOptions: StemRunOptions = { ...(options.options ?? base.options ?? {}), responseSchema: schema };
    const response = await this.run({ ...base, options: runOptions }, { ...options, options: runOptions });
    const value = parseJsonAnswer(response.text);
    return { response, value: options.parse ? options.parse(value) : (value as T) };
  }

  // Middleware
  /** Wraps this agent with agent and response middleware. */
  public asBuilder(): StemAgentBuilder {
    return new StemAgentBuilder(this);
  }
}

/** Adds agent and response middleware around any agent, including custom ones. */
export class StemAgentBuilder {
  private readonly calls: Array<{ m: string; callback: string }> = [];

  public constructor(private readonly agent: StemAgent) {}

  public useAgentMiddleware(middleware: AgentMiddleware): this {
    this.calls.push({ m: "UseAgentMiddleware", callback: agentMiddlewareCallback(middleware) });
    return this;
  }

  public useResponseMiddleware(middleware: ResponseMiddleware): this {
    this.calls.push({ m: "UseResponseMiddleware", callback: responseMiddlewareCallback(middleware) });
    return this;
  }

  public async build(): Promise<StemAgent> {
    const info = await invoke("agent.wrap", { agent: await this.agent.agentHandle(), calls: this.calls });
    const wrapped = new WrappedAgent(info, this.agent);
    return wrapped;
  }
}

class WrappedAgent extends StemAgent {
  public constructor(info: { handle: string; id: string; name: string; description?: string | null }, inner: StemAgent) {
    super(info);
    this.keepAlive = inner;
    // Events of the wrapped agent's sessions surface on the inner agent's emitter.
    for (const eventName of ["reasoning", "assistantMessageChunk", "toolCallsStarted", "toolResults", "executionPlanUpdated", "providerRetry", "statusMessage"]) {
      inner.on(eventName as any, (payload: any) => this.emit(eventName, payload));
    }
  }
}

/** The session view passed to {@link StemAgentBase.runCore}. */
export class CustomAgentSession {
  public readonly id: string;
  public readonly agentId: string;
  /** State saved with the session; set it in `runCore`. */
  public state: string | null;
  public metadata: Record<string, string>;

  /** @internal */
  public constructor(
    data: SessionJson,
    private readonly emitToken?: string,
  ) {
    this.id = data.id;
    this.agentId = data.agentId;
    this.state = data.state ?? null;
    this.metadata = { ...(data.metadata ?? {}) };
  }

  /** Streams text to callers listening through `onAssistantText`. */
  public async emit(text: string): Promise<void> {
    if (this.emitToken) {
      await invoke("next", { token: this.emitToken, args: { text } });
    }
  }
}

/**
 * Base class for agents written in JavaScript. Implement {@link runCore}. Each
 * session has a `state` string StemCode saves with it, so custom sessions
 * support serialize, deserialize, clone, stores, middleware and workflows.
 */
export abstract class StemAgentBase extends StemAgent {
  private registration?: Promise<string>;
  private callbackId?: string;

  protected constructor(options: { name?: string; id?: string; description?: string } = {}) {
    super({});
    this.info = { name: options.name, id: options.id, description: options.description };
  }

  /** Answers one request on a session this agent owns. */
  protected abstract runCore(request: StemRequest, session: CustomAgentSession): Promise<StemResponse | string> | StemResponse | string;

  /** Initial state for a new session. Override to set one. */
  protected createSessionState(_sessionId: string): Promise<string | null> | string | null {
    return null;
  }

  public override get name(): string {
    return this.info.name ?? this.constructor.name;
  }

  /** @internal */
  public override agentHandle(): Promise<string> {
    this.registration ??= (async () => {
      this.callbackId = register((kind, args) => this.dispatch(kind, args));
      const info = await invoke("agent.custom", {
        callback: this.callbackId,
        name: this.info.name ?? this.constructor.name,
        id: this.info.id,
        description: this.info.description,
      });
      this.info = info;
      track(this, info.handle);
      return info.handle as string;
    })();
    return this.registration;
  }

  private async dispatch(kind: string, args: any): Promise<unknown> {
    if (kind === "createSession") {
      return { state: await this.createSessionState(args.sessionId) };
    }

    const session = new CustomAgentSession(args.session, args.emit);
    const response = await this.runCore(args.request, session);
    return { response, state: session.state, metadata: session.metadata };
  }
}

// --- Session stores ----------------------------------------------------------

/** Storage for serialized sessions. Extend it and implement the four methods for your own storage. */
export abstract class StemSessionStore {
  protected handle?: Promise<string>;

  public abstract save(sessionId: string, serializedSession: string): Promise<void> | void;
  public abstract load(sessionId: string): Promise<string | null> | string | null;
  public abstract delete(sessionId: string): Promise<boolean> | boolean;
  public abstract list(): Promise<string[]> | string[];

  /** @internal */
  public ensureHandle(): Promise<string> {
    this.handle ??= invoke<string>("sessionStore.create", {
      kind: "custom",
      callback: register((kind, args) => this.dispatch(kind, args)),
    }).then((handle) => {
      track(this, handle);
      return handle;
    });
    return this.handle;
  }

  private async dispatch(kind: string, args: any): Promise<unknown> {
    switch (kind) {
      case "save":
        await this.save(args.sessionId, args.serializedSession);
        return null;
      case "load":
        return (await this.load(args.sessionId)) ?? null;
      case "delete":
        return Boolean(await this.delete(args.sessionId));
      case "list":
        return [...(await this.list())];
      default:
        throw new Error(`Unknown session store operation '${kind}'.`);
    }
  }
}

class BuiltInSessionStore extends StemSessionStore {
  public constructor(createArgs: Record<string, unknown>) {
    super();
    this.handle = invoke<string>("sessionStore.create", createArgs).then((handle) => {
      track(this, handle);
      return handle;
    });
    // Failures surface when the store is used.
    this.handle.catch(() => undefined);
  }

  public override ensureHandle(): Promise<string> {
    return this.handle!;
  }

  public async save(sessionId: string, serializedSession: string): Promise<void> {
    await invoke("sessionStore.save", { store: await this.handle, sessionId, serializedSession });
  }

  public async load(sessionId: string): Promise<string | null> {
    return invoke("sessionStore.load", { store: await this.handle, sessionId });
  }

  public async delete(sessionId: string): Promise<boolean> {
    return invoke("sessionStore.delete", { store: await this.handle, sessionId });
  }

  public async list(): Promise<string[]> {
    return invoke("sessionStore.list", { store: await this.handle });
  }
}

/** Process-local session store. */
export class InMemoryStemSessionStore extends BuiltInSessionStore {
  public constructor() {
    super({ kind: "memory" });
  }
}

/** Stores each session as a JSON file in `directory`. Writes are atomic. */
export class FileStemSessionStore extends BuiltInSessionStore {
  public constructor(directory: string) {
    super({ kind: "file", directory });
  }
}
