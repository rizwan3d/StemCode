import type { RunCallOptions } from "./client";
import { invoke, register, track, unregister, withSignal } from "./host";
import type { StemRunOptions, StemWorkflowCheckpointInfo } from "./models";
import type { StemAgent } from "./agents";

type MaybePromise<T> = T | Promise<T>;

class WorkflowSuspend {
  public constructor(
    public readonly key: string,
    public readonly prompt?: string,
  ) {}
}

/** What a step can see and do while it runs. */
export class StemWorkflowContext {
  public readonly runId: string;
  public readonly executorId: string;
  public readonly superstep: number;
  /** String values shared by every step of the run and saved with checkpoints. Changes are kept. */
  public readonly sharedState: Record<string, string>;
  private readonly responses: Record<string, string>;

  /** @internal */
  public constructor(data: any) {
    this.runId = data.runId;
    this.executorId = data.executorId;
    this.superstep = data.superstep;
    this.sharedState = { ...(data.sharedState ?? {}) };
    this.responses = { ...(data.responses ?? {}) };
  }

  /**
   * Returns the outside answer for `key`. Without one the run suspends with
   * this request, and the step runs again from the start once the run is
   * resumed with an answer.
   */
  public requestInput(key: string, prompt?: string): string {
    if (key in this.responses) {
      return this.responses[key];
    }
    throw new WorkflowSuspend(key, prompt);
  }
}

export type StepFunction<TIn = any, TOut = any> = (input: TIn, context: StemWorkflowContext) => MaybePromise<TOut>;

/**
 * One step of a workflow. Steps written in JavaScript exchange JSON values;
 * agent steps take text and return text.
 */
export class StemExecutor {
  private handle?: Promise<string>;

  private constructor(
    public readonly id: string,
    public readonly kind: "function" | "join" | "agent",
    private readonly createArgs: () => Promise<Record<string, unknown>>,
    private readonly keepAlive?: unknown,
  ) {}

  /** A step from `fn(input, context)`. */
  public static create<TIn = any, TOut = any>(id: string, fn: StepFunction<TIn, TOut>): StemExecutor {
    return new StemExecutor(id, "function", async () => ({ callback: register(stepCallback(fn)) }), fn);
  }

  /** A fan-in step: `fn(items, context)` gets every source's output, in source order. */
  public static join<TItem = any, TOut = any>(id: string, fn: StepFunction<TItem[], TOut>): StemExecutor {
    return new StemExecutor(id, "join", async () => ({ callback: register(stepCallback(fn)) }), fn);
  }

  /**
   * Runs an agent as a text-in, text-out step on a fresh session per run. As a
   * fan-in target, the sources' outputs are combined under a heading per source.
   */
  public static fromAgent(
    agent: StemAgent,
    id?: string,
    options: { promptTemplate?: (input: string) => MaybePromise<string>; runOptions?: StemRunOptions } = {},
  ): StemExecutor {
    const template = options.promptTemplate;
    const { onAssistantText: _ignored, ...runOptions } = options.runOptions ?? {};
    return new StemExecutor(
      id ?? agent.name,
      "agent",
      async () => ({
        agent: await agent.agentHandle(),
        promptTemplate: template ? register((_kind, args) => template(args.input)) : undefined,
        runOptions: options.runOptions ? runOptions : undefined,
      }),
      agent,
    );
  }

  /** @internal */
  public ensureHandle(): Promise<string> {
    this.handle ??= (async () => {
      const data = await invoke("executor.create", { kind: this.kind, id: this.id, ...(await this.createArgs()) });
      track(this, data.handle);
      return data.handle as string;
    })();
    return this.handle;
  }
}

function stepCallback(fn: StepFunction): (kind: string, args: any) => Promise<unknown> {
  return async (_kind, args) => {
    const context = new StemWorkflowContext(args.context ?? {});
    try {
      const output = await fn(args.input, context);
      return { output: output === undefined ? null : output, sharedState: context.sharedState };
    } catch (error) {
      if (error instanceof WorkflowSuspend) {
        return { suspend: { key: error.key, prompt: error.prompt }, sharedState: context.sharedState };
      }
      throw error;
    }
  };
}

type WorkflowCall =
  | { m: "AddExecutor" | "SetStart"; executor: StemExecutor }
  | { m: "AddParallel"; executors: StemExecutor[] }
  | { m: "AddEdge"; from: StemExecutor; to: StemExecutor; condition?: (value: any) => MaybePromise<boolean> }
  | { m: "AddFanOut"; from: StemExecutor; to: StemExecutor[] }
  | { m: "AddFanIn"; from: StemExecutor[]; to: StemExecutor };

/**
 * Connects steps into a workflow. Calls are recorded; {@link build} applies
 * them in order and reports the first invalid edge.
 */
export class StemWorkflowBuilder {
  private readonly calls: WorkflowCall[] = [];

  public constructor(public readonly name = "workflow") {}

  /** Adds a sequential stage. After {@link addParallel} it joins the parallel outputs. */
  public addExecutor(executor: StemExecutor): this {
    this.calls.push({ m: "AddExecutor", executor });
    return this;
  }

  /** Adds a stage whose steps all get the previous output and run at the same time. */
  public addParallel(...executors: StemExecutor[]): this {
    this.calls.push({ m: "AddParallel", executors });
    return this;
  }

  public setStart(executor: StemExecutor): this {
    this.calls.push({ m: "SetStart", executor });
    return this;
  }

  /** Sends `from` outputs to `to` (only when `condition(value)` is true). Edges may form loops. */
  public addEdge(from: StemExecutor, to: StemExecutor, condition?: (value: any) => MaybePromise<boolean>): this {
    this.calls.push({ m: "AddEdge", from, to, condition });
    return this;
  }

  public addFanOut(from: StemExecutor, ...to: StemExecutor[]): this {
    this.calls.push({ m: "AddFanOut", from, to });
    return this;
  }

  /** Waits for every source, then sends their outputs together to a join step or an agent step. */
  public addFanIn(from: StemExecutor[], to: StemExecutor): this {
    this.calls.push({ m: "AddFanIn", from, to });
    return this;
  }

  public async build(): Promise<StemWorkflow> {
    const builder = await invoke<string>("workflowBuilder.create", { name: this.name });
    const handles = (items: StemExecutor[]) => Promise.all(items.map((item) => item.ensureHandle()));
    try {
      for (const call of this.calls) {
        let payload: Record<string, unknown>;
        switch (call.m) {
          case "AddExecutor":
          case "SetStart":
            payload = { m: call.m, executor: await call.executor.ensureHandle() };
            break;
          case "AddParallel":
            payload = { m: call.m, executors: await handles(call.executors) };
            break;
          case "AddEdge": {
            const condition = call.condition;
            payload = {
              m: call.m,
              from: await call.from.ensureHandle(),
              to: await call.to.ensureHandle(),
              condition: condition ? register(async (_kind, args) => Boolean(await condition(args.value))) : undefined,
            };
            break;
          }
          case "AddFanOut":
            payload = { m: call.m, from: await call.from.ensureHandle(), to: await handles(call.to) };
            break;
          case "AddFanIn":
            payload = { m: call.m, from: await handles(call.from), to: await call.to.ensureHandle() };
            break;
        }
        await invoke("workflowBuilder.apply", { builder, call: payload });
      }

      const data = await invoke("workflowBuilder.build", { builder });
      return new StemWorkflow(data, [...this.calls]);
    } finally {
      await invoke("release", { handles: [builder] });
    }
  }
}

export interface StemWorkflowOutput {
  executorId: string;
  value: any;
}

export interface StemWorkflowInputRequest {
  key: string;
  executorId: string;
  prompt?: string | null;
}

export interface StemWorkflowEvent {
  kind: "executorStarted" | "executorCompleted" | "executorSuspended" | "superstepCompleted" | "checkpointSaved";
  runId: string;
  superstep: number;
  executorId?: string | null;
  value?: unknown;
}

export interface StemWorkflowRunResult {
  runId: string;
  status: "completed" | "suspended";
  outputs: StemWorkflowOutput[];
  pendingRequests: StemWorkflowInputRequest[];
  checkpoint: StemWorkflowCheckpointInfo;
}

/** The single output of a run (or the output of `executorId`). */
export function getOutput<T = any>(result: StemWorkflowRunResult, executorId?: string): T {
  const outputs = result.outputs.filter((item) => executorId === undefined || item.executorId === executorId);
  if (outputs.length !== 1) {
    throw new Error(`Expected exactly one output, found ${outputs.length}.`);
  }
  return outputs[0].value as T;
}

/** Storage for checkpoints. Extend it and implement `save`, `load` and `list`. */
export abstract class StemWorkflowCheckpointStore {
  protected handle?: Promise<string>;

  public abstract save(runId: string, checkpointId: string, serializedCheckpoint: string): Promise<void> | void;
  public abstract load(runId: string, checkpointId: string): Promise<string | null> | string | null;
  public abstract list(runId: string): Promise<string[]> | string[];

  /** @internal */
  public ensureHandle(): Promise<string> {
    this.handle ??= invoke<string>("checkpointStore.create", {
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
        await this.save(args.runId, args.checkpointId, args.serializedCheckpoint);
        return null;
      case "load":
        return (await this.load(args.runId, args.checkpointId)) ?? null;
      case "list":
        return [...(await this.list(args.runId))];
      default:
        throw new Error(`Unknown checkpoint store operation '${kind}'.`);
    }
  }
}

/** Process-local checkpoint store. */
export class InMemoryStemWorkflowCheckpointStore extends StemWorkflowCheckpointStore {
  public constructor() {
    super();
    this.handle = invoke<string>("checkpointStore.create", { kind: "memory" }).then((handle) => {
      track(this, handle);
      return handle;
    });
    this.handle.catch(() => undefined);
  }

  public override ensureHandle(): Promise<string> {
    return this.handle!;
  }

  public async save(runId: string, checkpointId: string, serializedCheckpoint: string): Promise<void> {
    await invoke("checkpointStore.save", { store: await this.handle, runId, checkpointId, serializedCheckpoint });
  }

  public async load(runId: string, checkpointId: string): Promise<string | null> {
    return invoke("checkpointStore.load", { store: await this.handle, runId, checkpointId });
  }

  public async list(runId: string): Promise<string[]> {
    return invoke("checkpointStore.list", { store: await this.handle, runId });
  }
}

export interface StemWorkflowRunOptions extends RunCallOptions {
  /** Saves a checkpoint after every round. Omit to keep checkpoints in memory only. */
  checkpointStore?: StemWorkflowCheckpointStore;
  /** Stops runaway loops. Default 100. */
  maxSupersteps?: number;
  onEvent?: (event: StemWorkflowEvent) => void;
  runId?: string;
}

/** An executable workflow. Build one with {@link StemWorkflowBuilder}. */
export class StemWorkflow {
  public readonly name: string;
  public readonly start: string;
  public readonly executorIds: string[];
  private readonly handle: string;

  /** @internal */
  public constructor(
    data: { handle: string; name: string; start: string; executors: string[] },
    private readonly keepAlive: unknown,
  ) {
    this.handle = data.handle;
    this.name = data.name;
    this.start = data.start;
    this.executorIds = data.executors;
    track(this, data.handle);
  }

  /** Starts a new run with a JSON value as input. */
  public run(input: unknown, options: StemWorkflowRunOptions = {}): Promise<StemWorkflowRunResult> {
    return this.execute("workflow.run", { input: input === undefined ? null : input }, options);
  }

  /** Continues from a checkpoint, answering pending input requests by key. Also retries after a failure. */
  public resume(
    checkpoint: StemWorkflowCheckpointInfo,
    responses: Record<string, string> = {},
    options: StemWorkflowRunOptions = {},
  ): Promise<StemWorkflowRunResult> {
    return this.execute("workflow.resume", { checkpoint: checkpoint.handle, responses }, options);
  }

  public async resumeFromStore(
    runId: string,
    checkpointId: string,
    store: StemWorkflowCheckpointStore,
    responses: Record<string, string> = {},
    options: StemWorkflowRunOptions = {},
  ): Promise<StemWorkflowRunResult> {
    return this.execute(
      "workflow.resumeFromStore",
      { runId, checkpointId, store: await store.ensureHandle(), responses },
      options,
    );
  }

  public serializeCheckpoint(checkpoint: StemWorkflowCheckpointInfo): Promise<string> {
    return invoke("workflow.serializeCheckpoint", { workflow: this.handle, checkpoint: checkpoint.handle });
  }

  public deserializeCheckpoint(serializedCheckpoint: string): Promise<StemWorkflowCheckpointInfo> {
    return invoke("workflow.deserializeCheckpoint", { workflow: this.handle, serializedCheckpoint });
  }

  private async execute(op: string, args: Record<string, unknown>, options: StemWorkflowRunOptions): Promise<StemWorkflowRunResult> {
    const onEvent = options.onEvent;
    const eventCallback = onEvent ? register((_kind, payload) => onEvent(payload)) : undefined;
    try {
      const runOptions = {
        checkpointStore: options.checkpointStore ? await options.checkpointStore.ensureHandle() : undefined,
        maxSupersteps: options.maxSupersteps,
        eventCallback,
        runId: options.runId,
      };
      return await withSignal(options.signal, (cancel) =>
        invoke<StemWorkflowRunResult>(op, { workflow: this.handle, options: runOptions, cancel, ...args }),
      );
    } finally {
      unregister(eventCallback);
    }
  }
}
