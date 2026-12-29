import { invoke, register, track } from "./host";
import { ToolResultStatus } from "./models";

/** Where and why a tool is being called. */
export interface ToolContext {
  toolCallId: string;
  toolName: string;
  sessionId: string;
  workspacePath: string;
  workingDirectory: string;
  executionPhase: string;
}

/** An explicit tool result. Handlers may also return a string or any JSON value. */
export class ToolResult {
  public constructor(
    public readonly status: ToolResultStatus = ToolResultStatus.Success,
    public readonly message = "Tool completed.",
    public readonly jsonResult = "{}",
  ) {}

  public static success(message: string, data?: unknown): ToolResult {
    return new ToolResult(ToolResultStatus.Success, message, JSON.stringify(data ?? { result: message }));
  }

  public static error(message: string, data?: unknown): ToolResult {
    return new ToolResult(ToolResultStatus.ExecutionError, message, JSON.stringify(data ?? { error: message }));
  }

  public static invalidArguments(message: string, data?: unknown): ToolResult {
    return new ToolResult(ToolResultStatus.InvalidArguments, message, JSON.stringify(data ?? { error: message }));
  }

  public static permissionDenied(message: string, data?: unknown): ToolResult {
    return new ToolResult(ToolResultStatus.PermissionDenied, message, JSON.stringify(data ?? { error: message }));
  }

  public toJSON(): { status: string; message: string; jsonResult: string } {
    return { status: this.status, message: this.message, jsonResult: this.jsonResult };
  }
}

export type ToolHandler = (args: any, context: ToolContext) => unknown | Promise<unknown>;

export interface ToolDefinition {
  name: string;
  description: string;
  handler: ToolHandler;
  /** JSON Schema of the arguments. Defaults to an empty object schema. */
  schema?: object;
  /** `automatic` (default) or `requireApproval`. */
  approvalMode?: "automatic" | "requireApproval";
  tags?: string[];
  /** Full permission requirements JSON, overriding `approvalMode` and `tags`. */
  permissionRequirements?: object;
}

/**
 * A tool the agent can call. It only runs when the active profile enables it:
 * `useProfile({ enabledTools: [name] })`, or a profile that allows dynamic tools.
 */
export class Tool {
  private callbackId?: string;

  public constructor(public readonly definition: ToolDefinition) {}

  public get name(): string {
    return this.definition.name;
  }

  /** @internal */
  public toSpec(): Record<string, unknown> {
    this.callbackId ??= register((_kind, args) => this.execute(args));
    const { name, description, schema, approvalMode, tags, permissionRequirements } = this.definition;
    return {
      name,
      description,
      schema: schema ?? { type: "object", properties: {} },
      approvalMode: approvalMode ?? "automatic",
      tags: tags ?? ["custom"],
      permissionRequirements,
      callback: this.callbackId,
    };
  }

  private async execute(args: any): Promise<unknown> {
    const context: ToolContext = {
      toolCallId: args.toolCallId,
      toolName: args.toolName,
      sessionId: args.sessionId,
      workspacePath: args.workspacePath,
      workingDirectory: args.workingDirectory,
      executionPhase: args.executionPhase,
    };
    const result = await this.definition.handler(args.arguments ?? {}, context);
    return normalizeToolResult(this.name, result);
  }
}

/** Creates a {@link Tool}. */
export function tool(definition: ToolDefinition): Tool {
  return new Tool(definition);
}

export interface DynamicToolProviderStatus {
  name: string;
  kind?: string;
  enabled?: boolean;
  isAvailable?: boolean;
  toolCount?: number;
  details?: string;
}

/** A tool set that can change while agents run. Call {@link update} to replace it. */
export class DynamicToolProvider {
  private handle?: Promise<string>;

  public constructor(
    private tools: Tool[] = [],
    private statuses: DynamicToolProviderStatus[] = [],
  ) {}

  public async update(tools: Tool[], statuses: DynamicToolProviderStatus[] = []): Promise<void> {
    this.tools = tools;
    this.statuses = statuses;
    if (this.handle) {
      await invoke("toolProvider.update", { provider: await this.handle, ...this.spec() });
    }
  }

  /** @internal */
  public ensureHandle(): Promise<string> {
    this.handle ??= invoke<string>("toolProvider.create", this.spec()).then((handle) => {
      track(this, handle);
      return handle;
    });
    return this.handle;
  }

  private spec(): Record<string, unknown> {
    return { tools: this.tools.map((item) => item.toSpec()), statuses: this.statuses };
  }
}

export function normalizeToolResult(toolName: string, result: unknown): unknown {
  if (result instanceof ToolResult) {
    return result.toJSON();
  }
  if (result === undefined || result === null) {
    return ToolResult.success(`Tool '${toolName}' completed.`).toJSON();
  }
  if (typeof result === "string") {
    return ToolResult.success(result).toJSON();
  }
  return new ToolResult(ToolResultStatus.Success, `Tool '${toolName}' completed.`, JSON.stringify(result)).toJSON();
}
