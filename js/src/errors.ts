import type { StemWorkflowCheckpointInfo } from "./models";

export interface ErrorEnvelope {
  type?: string;
  dotnetType?: string;
  message?: string;
  details?: Record<string, any>;
}

/** A StemCode SDK call failed in .NET. */
export class StemCodeError extends Error {
  /** Short category: `argument`, `disposed`, `canceled`, `structuredOutput`, `workflow`, ... */
  public readonly errorType: string;
  /** Full name of the .NET exception. */
  public readonly dotnetType?: string;
  public readonly details: Record<string, any>;

  public constructor(message: string, errorType = "error", dotnetType?: string, details: Record<string, any> = {}) {
    super(message);
    this.name = new.target.name;
    this.errorType = errorType;
    this.dotnetType = dotnetType;
    this.details = details;
  }
}

/** The answer did not match the requested JSON Schema after every attempt. */
export class StemStructuredOutputError extends StemCodeError {
  public get responseText(): string {
    return String(this.details.responseText ?? "");
  }

  public get errors(): string[] {
    return [...(this.details.errors ?? [])];
  }
}

/** A workflow step failed. `checkpoint` is the last checkpoint before the failing round. */
export class StemWorkflowError extends StemCodeError {
  public checkpoint?: StemWorkflowCheckpointInfo;

  public get executorId(): string {
    return String(this.details.executorId ?? "");
  }
}

/** The agent needed interactive input and no interaction handler was configured. */
export class StemCodeInteractionRequiredError extends StemCodeError {}

/** The operation was aborted through an AbortSignal. */
export class StemCodeCanceledError extends StemCodeError {}

const errorTypes: Record<string, typeof StemCodeError> = {
  structuredOutput: StemStructuredOutputError,
  workflow: StemWorkflowError,
  interactionRequired: StemCodeInteractionRequiredError,
  canceled: StemCodeCanceledError,
};

export function errorFromEnvelope(error: ErrorEnvelope, takeFailure: (id: string | undefined) => unknown): unknown {
  const errorType = error.type ?? "error";
  const details = error.details ?? {};
  const message = error.message ?? "StemCode SDK call failed.";

  // The failure started in JavaScript code: hand back the original error.
  const original = takeFailure(details.callbackErrorType);

  const ErrorType = errorTypes[errorType] ?? StemCodeError;
  const result = new ErrorType(message, errorType, error.dotnetType, details);
  if (result instanceof StemWorkflowError) {
    result.checkpoint = details.checkpoint;
    if (original !== undefined) {
      (result as { cause?: unknown }).cause = original;
    }
    return result;
  }

  return original !== undefined ? original : result;
}
