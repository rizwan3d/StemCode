import fs from "fs";
import path from "path";

/** Name of the .NET `ActivitySource` that SDK spans are emitted on. */
export const ACTIVITY_SOURCE_NAME = "StemCode.Sdk";

export const ReasoningEffort = {
  None: "none",
  Minimal: "minimal",
  Low: "low",
  Medium: "medium",
  High: "high",
  XHigh: "xhigh",
  Max: "max",
} as const;
export type ReasoningEffort = (typeof ReasoningEffort)[keyof typeof ReasoningEffort];

/** Answer to a tool approval request. The `*ForAgent` choices are remembered for the session. */
export const PermissionApprovalChoice = {
  AllowOnce: "allowOnce",
  AllowForAgent: "allowForAgent",
  DenyOnce: "denyOnce",
  DenyForAgent: "denyForAgent",
} as const;
export type PermissionApprovalChoice = (typeof PermissionApprovalChoice)[keyof typeof PermissionApprovalChoice];

export const OpenAiTransport = {
  ChatCompletions: "chatCompletions",
  Responses: "responses",
  Auto: "auto",
} as const;
export type OpenAiTransport = (typeof OpenAiTransport)[keyof typeof OpenAiTransport];

export const ToolResultStatus = {
  Success: "success",
  InvalidArguments: "invalidArguments",
  NotFound: "notFound",
  ExecutionError: "executionError",
  PermissionDenied: "permissionDenied",
} as const;
export type ToolResultStatus = (typeof ToolResultStatus)[keyof typeof ToolResultStatus];

/** Names of the tools in the `build` profile selected by `useBuildTool()`. */
export const StemCodeBuildTools = {
  ProfileName: "build",
  AgentDelegate: "agent_delegate",
  AgentOrchestrate: "agent_orchestrate",
  ApplyPatch: "apply_patch",
  AskQuestion: "ask_question",
  CodebaseIndex: "codebase_index",
  CodeIntelligence: "code_intelligence",
  DirectoryList: "directory_list",
  FileDelete: "file_delete",
  FileRead: "file_read",
  InsertContent: "insert_content",
  FileWrite: "file_write",
  HeadlessBrowser: "headless_browser",
  PlanningMode: "planning_mode",
  RepoMemory: "repo_memory",
  SearchFiles: "search_files",
  SearchAndReplace: "search_and_replace",
  ShellCommand: "shell_command",
  SkillLoad: "skill_load",
  TextSearch: "text_search",
  UpdatePlan: "update_plan",
  WebSearch: "web_search",
} as const;

export type StemCodeProvider =
  | "anthropic"
  | "openai"
  | "google-ai-studio"
  | "openrouter"
  | "deepseek"
  | "groq"
  | "cerebras"
  | "ollama"
  | "lm-studio"
  | "openai-compatible";

// --- Client results ---------------------------------------------------------

export interface StemCodeConversationMessage {
  role: string;
  content: string;
  reasoningContent?: string | null;
  reasoningDetailsJson?: string | null;
}

export interface StemCodeSession {
  sessionId: string;
  providerName: string;
  modelId: string;
  agentProfileName: string;
  thinkingMode: string;
  reasoningEffort?: string | null;
  showThinking: boolean;
  sectionTitle: string;
  isResumedSection: boolean;
  availableModelIds: string[];
  conversationHistory: StemCodeConversationMessage[];
}

export interface StemCodeToolCall {
  id: string;
  name: string;
  argumentsJson: string;
}

export interface StemCodeToolInvocationResult {
  toolCallId: string;
  toolName: string;
  toolNameRecognized: boolean;
  status: ToolResultStatus | string;
  isSuccess: boolean;
  message: string;
  jsonResult: string;
}

export interface StemCodeToolExecutionBatchResult {
  hasFailures: boolean;
  displayText: string;
  results: StemCodeToolInvocationResult[];
}

export interface StemCodeTurnMetrics {
  inputTokens: number;
  outputTokens: number;
  cachedInputTokens: number;
  elapsedMs: number;
}

export interface StemCodeTurnResult {
  kind: string;
  responseText: string;
  reasoningText?: string | null;
  toolExecutionResult?: StemCodeToolExecutionBatchResult | null;
  metrics?: StemCodeTurnMetrics | null;
}

export interface StemCodeCommandResult {
  command: {
    exitRequested: boolean;
    message?: string | null;
    feedbackKind: string;
    replaySession: boolean;
  };
  session: StemCodeSession;
}

export interface StemCodeEvents {
  reasoning: [{ reasoningText: string; sessionId?: string }];
  assistantMessageChunk: [{ text: string; sessionId?: string }];
  toolCallsStarted: [{ toolCalls: StemCodeToolCall[]; sessionId?: string }];
  toolResults: [StemCodeToolExecutionBatchResult & { sessionId?: string }];
  executionPlanUpdated: [{ displayText: string; sessionId?: string }];
  providerRetry: [{ displayText: string; sessionId?: string }];
  statusMessage: [{ severity: string; message: string; sessionId?: string }];
}

// --- Requests and responses -------------------------------------------------

/** A file or image sent with a prompt. */
export interface Attachment {
  name: string;
  mediaType: string;
  contentBase64?: string;
  textContent?: string | null;
}

export const Attachments = {
  fromFile(filePath: string, mediaType?: string): Attachment {
    const data = fs.readFileSync(filePath);
    const type = mediaType ?? guessMediaType(filePath);
    const isText = type.startsWith("text/") || type === "application/json" || type === "application/xml";
    return {
      name: path.basename(filePath),
      mediaType: type,
      contentBase64: data.toString("base64"),
      textContent: isText ? data.toString("utf8") : null,
    };
  },
  fromText(name: string, text: string, mediaType = "text/plain"): Attachment {
    return { name, mediaType, contentBase64: Buffer.from(text, "utf8").toString("base64"), textContent: text };
  },
};

function guessMediaType(filePath: string): string {
  const types: Record<string, string> = {
    ".png": "image/png",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".gif": "image/gif",
    ".webp": "image/webp",
    ".pdf": "application/pdf",
    ".json": "application/json",
    ".xml": "application/xml",
    ".md": "text/markdown",
    ".txt": "text/plain",
    ".csv": "text/csv",
  };
  return types[path.extname(filePath).toLowerCase()] ?? "text/plain";
}

/** Options for one agent run. Omitted values keep the agent's configuration. */
export interface StemRunOptions {
  modelId?: string;
  reasoningEffort?: ReasoningEffort;
  thinkingEnabled?: boolean;
  additionalInstructions?: string;
  /** JSON Schema the final answer must match (see `StemAgent.runTyped`). */
  responseSchema?: object | string;
  /** How many answers may be attempted when a schema is set. Default 3. */
  maxStructuredOutputAttempts?: number;
  /** Receives assistant text as it streams for this run. */
  onAssistantText?: (text: string) => void;
  /** Free-form values for middleware and custom agents. */
  properties?: Record<string, unknown>;
}

/** One request to an agent. */
export interface StemRequest {
  prompt: string;
  attachments?: Attachment[];
  options?: StemRunOptions;
}

export interface StemUsage {
  inputTokens: number;
  outputTokens: number;
  cachedInputTokens: number;
  totalTokens: number;
  elapsedMs: number;
}

/** The completed answer from an agent run. */
export interface StemResponse {
  text: string;
  reasoning?: string | null;
  agentId?: string | null;
  sessionId?: string | null;
  usage?: StemUsage | null;
  turnResult?: StemCodeTurnResult | null;
  properties?: Record<string, unknown>;
}

/** A response whose text was parsed into a typed value. */
export interface StemTypedResponse<T> {
  response: StemResponse;
  value: T;
}

// --- Configuration ----------------------------------------------------------

/** A programmatic agent profile for `useProfile`. Tools must be listed in `enabledTools`. */
export interface AgentProfile {
  name?: string;
  description?: string;
  systemPrompt?: string;
  enabledTools?: string[];
  allowDynamicTools?: boolean;
  includeWorkspaceContext?: boolean;
  mode?: "primary" | "subagent";
  editMode?: "allowEdits" | "readOnly";
  shellMode?: "default" | "safeInspectionOnly";
  behaviorIntent?: string;
  fullToolOutput?: boolean;
  persistence?: "default" | "memoryOnly";
}

/** A Model Context Protocol server for `addMcpServer`. Set `command` (stdio) or `url` (HTTP). */
export interface McpServerConfiguration {
  name: string;
  command?: string;
  args?: string[];
  url?: string;
  cwd?: string;
  env?: Record<string, string>;
  envVars?: string[];
  httpHeaders?: Record<string, string>;
  envHttpHeaders?: Record<string, string>;
  bearerTokenEnvVar?: string;
  enabled?: boolean;
  required?: boolean;
  enabledTools?: string[];
  disabledTools?: string[];
  defaultToolsApprovalMode?: string;
  toolApprovalModes?: Record<string, string>;
  startupTimeoutSeconds?: number;
  toolTimeoutSeconds?: number;
  source?: string;
}

// --- Callback payloads ------------------------------------------------------

export interface ToolApprovalRequest {
  agentName: string;
  toolName: string;
  toolKind: string;
  toolTags: string[];
  subjects: string[];
  reason: string;
}

export interface PreparedRequestMetadata {
  provider: string;
  endpoint?: string | null;
  model: string;
  toolCount: number;
  reasoningEffort?: string | null;
  thinkingMode?: string | null;
  openAiTransport: string;
}

export interface LogEntry {
  level: string;
  category: string;
  eventId: number;
  message: string;
  exception?: string | null;
}

/** A finished SDK span from the `StemCode.Sdk` activity source. */
export interface Span {
  name: string;
  operationName: string;
  traceId: string;
  spanId: string;
  parentSpanId?: string | null;
  startTimeUtc: string;
  durationMs: number;
  status: string;
  statusDescription?: string | null;
  tags: Record<string, unknown>;
}

export interface AgentProfileInfo {
  name: string;
  description: string;
  isSubagent: boolean;
}

export interface AvailableModel {
  id: string;
  contextWindowTokens?: number | null;
}

/** The provider request seen by `configureRequest` and model middleware. Change it in place. */
export interface ProviderRequest {
  provider: string;
  baseUrl?: string | null;
  modelId: string;
  systemPrompt?: string | null;
  reasoningEffort?: string | null;
  thinkingMode?: string | null;
  showThinking: boolean;
  messages: Array<{
    role: string;
    content?: string | null;
    toolCallId?: string | null;
    toolCalls: StemCodeToolCall[];
    reasoningContent?: string | null;
    attachments: Attachment[];
  }>;
  tools: Array<{ name: string; description: string; schema: object }>;
}

/** A provider payload returned by `next()` in model middleware. Return it, or `{ text }` / `{ toolCalls }`. */
export interface ModelPayload {
  provider?: string;
  rawContent?: string;
  responseId?: string | null;
  retryCount?: number;
  assistantMessageWasStreamed?: boolean;
  text?: string | null;
  reasoning?: string | null;
  toolCalls?: Array<StemCodeToolCall | { id?: string; name: string; arguments?: object }>;
  usage?: Record<string, number | null>;
}

export interface StemWorkflowCheckpointInfo {
  handle: string;
  checkpointId: string;
  workflowName: string;
  runId: string;
  superstep: number;
  isSuspended: boolean;
  createdAtUtc: string;
}
