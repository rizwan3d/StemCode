import fs from "fs";
import path from "path";
import { errorFromEnvelope, type ErrorEnvelope } from "./errors";

/** Version of the interop protocol this package speaks. */
const PROTOCOL_VERSION = 1;

type EdgeCallback = (error: Error | null, result?: unknown) => void;
type EdgeFunction = (input: unknown, callback: EdgeCallback) => void;
type EdgeModule = {
  func(options: { assemblyFile: string; typeName: string; methodName: string }): EdgeFunction;
};

/** A function .NET can call back: receives the callback kind and its arguments. */
export type CallbackFn = (kind: string, args: any) => unknown;

export interface RuntimeInfo {
  protocolVersion: number;
  version?: string;
  activitySourceName: string;
  buildProfileName: string;
  buildTools: string[];
  reasoningEfforts: string[];
}

let bridge: EdgeFunction | undefined;
let runtimePathOverride: string | undefined;
let loading: Promise<RuntimeInfo> | undefined;
let nextId = 1;
const callbacks = new Map<string, CallbackFn>();
const failures = new Map<string, unknown>();

/**
 * Chooses the StemCode runtime folder (or StemCode.dll path) before first use.
 * Defaults to `STEMCODE_DOTNET_PATH`, then the bundled `dotnet/` folder.
 */
export function configureRuntime(runtimePath?: string): void {
  if (runtimePath && bridge && path.resolve(runtimePath) !== runtimePathOverride) {
    throw new Error("The StemCode runtime is already loaded; configureRuntime must be called before first use.");
  }
  runtimePathOverride = runtimePath ? path.resolve(runtimePath) : runtimePathOverride;
}

/** Loads the runtime (once) and returns its description. */
export function ensureLoaded(runtimePath?: string): Promise<RuntimeInfo> {
  if (runtimePath) {
    configureRuntime(runtimePath);
  }

  loading ??= (async () => {
    const info = await send<RuntimeInfo>("info", {}, true);
    if (info.protocolVersion !== PROTOCOL_VERSION) {
      throw new Error(
        `The loaded StemCode.dll speaks interop protocol ${info.protocolVersion}, but this package needs ${PROTOCOL_VERSION}. ` +
          "Install matching versions of stemcode-sdk and the StemCode runtime.",
      );
    }
    return info;
  })();
  loading.catch(() => {
    loading = undefined;
  });
  return loading;
}

/** Runs one interop request. */
export async function invoke<T = any>(op: string, args: Record<string, unknown> = {}): Promise<T> {
  await ensureLoaded();
  return send<T>(op, args, false);
}

async function send<T>(op: string, args: Record<string, unknown>, installDispatcher: boolean): Promise<T> {
  const fn = getBridge();
  const input: Record<string, unknown> = { json: JSON.stringify({ op, args: dropUndefined(args) }) };
  if (installDispatcher) {
    input.dispatcher = dispatch;
  }

  const reply = await new Promise<string>((resolve, reject) => {
    fn(input, (error, result) => (error ? reject(error) : resolve(String(result))));
  });

  const envelope = JSON.parse(reply) as { ok: boolean; result?: T; error?: ErrorEnvelope };
  if (envelope.ok) {
    return envelope.result as T;
  }
  throw errorFromEnvelope(envelope.error ?? { message: "StemCode SDK call failed." }, takeFailure);
}

/** Registers a callback and returns its id. */
export function register(fn: CallbackFn): string {
  const id = `js${nextId++}`;
  callbacks.set(id, fn);
  return id;
}

export function unregister(id: string | undefined): void {
  if (id) {
    callbacks.delete(id);
  }
}

function dispatch(message: string, callback: EdgeCallback): void {
  void (async () => {
    try {
      const payload = JSON.parse(message) as { callback: string; kind: string; args: unknown };
      const fn = callbacks.get(payload.callback);
      if (!fn) {
        throw new Error("The callback is no longer registered.");
      }
      const result = await fn(payload.kind, payload.args ?? {});
      return JSON.stringify({ ok: true, result: result === undefined ? null : result }, jsonReplacer);
    } catch (error) {
      const failureId = `js-error-${nextId++}`;
      failures.set(failureId, error);
      if (failures.size > 256) {
        failures.delete(failures.keys().next().value as string);
      }
      const text = error instanceof Error ? error.message || error.name : String(error);
      return JSON.stringify({ ok: false, error: { message: text, type: failureId } });
    }
  })().then((reply) => callback(null, reply));
}

function takeFailure(id: string | undefined | null): unknown {
  if (!id || !failures.has(id)) {
    return undefined;
  }
  const failure = failures.get(id);
  failures.delete(id);
  return failure;
}

const releaser =
  typeof FinalizationRegistry === "undefined"
    ? undefined
    : new FinalizationRegistry<string[]>((handles) => {
        if (bridge) {
          invoke("release", { handles }).catch(() => undefined);
        }
      });

/** Releases .NET handles when `owner` is garbage collected. */
export function track(owner: object, ...handles: Array<string | undefined>): void {
  const live = handles.filter((handle): handle is string => Boolean(handle));
  if (live.length > 0) {
    releaser?.register(owner, live);
  }
}

function getBridge(): EdgeFunction {
  if (bridge) {
    return bridge;
  }

  const runtimeDirectory = resolveRuntimeDirectory(runtimePathOverride);
  process.env.EDGE_USE_CORECLR = process.env.EDGE_USE_CORECLR || "1";
  // edge-js starts .NET from an app folder whose deps list its EdgeJs assembly;
  // its own bootstrap folder is one. StemCode.dll and its dependencies load
  // from `runtimeDirectory` through `assemblyFile`.
  if (!process.env.EDGE_APP_ROOT) {
    const bootstrap = path.join(path.dirname(require.resolve("edge-js")), "bootstrap", "bin", "Release");
    process.env.EDGE_APP_ROOT = fs.existsSync(bootstrap) ? bootstrap : runtimeDirectory;
  }

  // eslint-disable-next-line @typescript-eslint/no-require-imports
  const edge = require("edge-js") as EdgeModule;
  bridge = edge.func({
    assemblyFile: path.join(runtimeDirectory, "StemCode.dll"),
    typeName: "StemCode.Sdk.Js.StemCodeEdgeBridge",
    methodName: "Invoke",
  });
  return bridge;
}

function resolveRuntimeDirectory(runtimePath?: string): string {
  const candidate = runtimePath || process.env.STEMCODE_DOTNET_PATH || path.join(__dirname, "..", "dotnet");
  const resolved = path.resolve(candidate);
  const stats = fs.existsSync(resolved) ? fs.statSync(resolved) : undefined;
  const runtimeDirectory = stats?.isFile() ? path.dirname(resolved) : resolved;
  const assemblyPath = path.join(runtimeDirectory, "StemCode.dll");

  if (!fs.existsSync(assemblyPath)) {
    throw new Error(
      `StemCode.dll was not found at ${assemblyPath}. Run "npm run build:dotnet" from the js package, ` +
        "install a packaged build, or set STEMCODE_DOTNET_PATH to a published StemCode SDK directory.",
    );
  }

  return runtimeDirectory;
}

/** Removes `undefined` values (JSON has no undefined). */
export function dropUndefined(value: unknown): unknown {
  if (Array.isArray(value)) {
    return value.map(dropUndefined);
  }
  if (value && typeof value === "object" && Object.getPrototypeOf(value) === Object.prototype) {
    const result: Record<string, unknown> = {};
    for (const [key, item] of Object.entries(value)) {
      if (item !== undefined) {
        result[key] = dropUndefined(item);
      }
    }
    return result;
  }
  return value;
}

function jsonReplacer(_key: string, value: unknown): unknown {
  if (value && typeof value === "object" && typeof (value as { toJSON?: unknown }).toJSON === "function") {
    return value;
  }
  if (value instanceof Map) {
    return Object.fromEntries(value);
  }
  if (value instanceof Set) {
    return [...value];
  }
  return value;
}

/** Links an AbortSignal to a .NET cancellation token for one call. */
export async function withSignal<T>(
  signal: AbortSignal | undefined,
  run: (cancel: string | undefined) => Promise<T>,
): Promise<T> {
  if (!signal) {
    return run(undefined);
  }
  if (signal.aborted) {
    throw signal.reason instanceof Error ? signal.reason : new Error("The operation was aborted.");
  }

  const token = await invoke<string>("cancel.create");
  const onAbort = () => {
    invoke("cancel.trigger", { token }).catch(() => undefined);
  };
  signal.addEventListener("abort", onAbort, { once: true });
  try {
    return await run(token);
  } finally {
    signal.removeEventListener("abort", onAbort);
    invoke("release", { handles: [token] }).catch(() => undefined);
  }
}
