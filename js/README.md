# stemcode-sdk

JavaScript and TypeScript SDK for running StemCode agents from Node.js.

`stemcode-sdk` loads the .NET `StemCode.Sdk` in-process through
[`edge-js`](https://github.com/agracio/edge-js), so every feature of the .NET
SDK is available with JavaScript names: providers, agents and sessions, typed
output, middleware, custom tools, tool approval, MCP servers, workflows with
checkpoints, observability and more.

Model calls, tools, middleware and workflow steps can all be written in
JavaScript; StemCode calls them back while it runs. Every API returns promises
and ships with TypeScript types.

## Contents

- [Requirements](#requirements)
- [Install](#install)
- [Quick start](#quick-start)
- [Providers](#providers)
- [Builder options](#builder-options)
- [Events](#events)
- [Agents and sessions](#agents-and-sessions)
- [Run options, streaming and attachments](#run-options-streaming-and-attachments)
- [Typed output](#typed-output)
- [Saving and resuming sessions](#saving-and-resuming-sessions)
- [Custom tools](#custom-tools)
- [Tool approval](#tool-approval)
- [Interactive prompts](#interactive-prompts)
- [MCP servers](#mcp-servers)
- [Middleware](#middleware)
- [Request hooks](#request-hooks)
- [Bring your own model (chat client)](#bring-your-own-model-chat-client)
- [Custom agents](#custom-agents)
- [Workflows](#workflows)
- [Observability](#observability)
- [Discovery](#discovery)
- [Cancellation](#cancellation)
- [Errors](#errors)
- [Runtime path](#runtime-path)
- [Working from this repository](#working-from-this-repository)

## Requirements

- Node.js 18 or newer
- A .NET runtime that can run the bundled StemCode target framework (.NET 10)
- Native build tools if `edge-js` needs to compile for your Node/platform pair

## Install

Package page: <https://www.npmjs.com/package/stemcode-sdk>

```bash
npm install stemcode-sdk
```

## Quick start

```ts
import { StemCodeClient } from "stemcode-sdk";

const client = StemCodeClient.builder()
  .useOpenAi(process.env.STEMCODE_API_KEY!, "gpt-5")
  .useBuildTool()
  .withWorkspace(process.cwd())
  .autoApproveTools()
  .build();

client.on("assistantMessageChunk", ({ text }) => process.stdout.write(text));

const session = await client.initialize();
console.log(`Using ${session.providerName} / ${session.modelId}`);
const result = await client.runTurn("Summarize the SDK entry points.");
console.log(result.responseText);
await client.dispose();
```

`StemCodeClient` is the interactive, single-conversation client (turns, slash
commands, events). For applications, use agents: `buildAgent()` gives a
`StemAgent` with explicit sessions, run options, typed output and middleware.

The options constructor from earlier versions still works:

```js
const client = new StemCodeClient({
  provider: "openai",            // anthropic, openai, google-ai-studio, openrouter, deepseek,
  apiKey: process.env.KEY,       // groq, cerebras, ollama, lmstudio, openai-compatible
  model: "gpt-5",
  workspace: process.cwd(),
  useBuildTool: true,
  autoApproveTools: true,
});
```

## Providers

| Method | Notes |
| --- | --- |
| `useAnthropic(apiKey, model?)` | |
| `useOpenAi(apiKey, model?, transport = "chatCompletions")` | `transport`: `chatCompletions`, `responses`, `auto` (`OpenAiTransport`) |
| `useGoogleAiStudio(apiKey, model?)` | |
| `useOpenRouter(apiKey, model?)` | |
| `useDeepSeek(apiKey, model?)` | |
| `useGroq(apiKey, model?)` | |
| `useCerebras(apiKey, model?)` | |
| `useOllama(baseUrl?, model?)` | Local Ollama, no key |
| `useLmStudio(baseUrl?, model?)` | Local LM Studio, no key |
| `useOpenAiCompatible(baseUrl, apiKey, model?)` | Any OpenAI-compatible endpoint |
| `useProvider({ providerKind, baseUrl?, apiKey?, model?, openAiTransport? })` | Explicit provider profile, for example `ollamaCloud` |
| `useChatClient(handler, modelId?)` | Your own JavaScript model function (see [chat client](#bring-your-own-model-chat-client)) |

`withModel(modelId)` changes the model after the provider is chosen.

## Builder options

| Method | What it does |
| --- | --- |
| `withWorkspace(path)` | Folder the agent works in |
| `useBuildTool()` | Coding agent with the full build tool set (`StemCodeBuildTools`) |
| `withProfile(name)` | Built-in or workspace agent profile by name |
| `useProfile({ ... })` | Profile defined in code (tools, prompt, edit and shell modes) |
| `withoutProfile()` / `withoutTools()` | Plain chat, no tools |
| `withSystemPrompt(text)` | Adds to the StemCode system prompt |
| `withExactSystemPrompt(text)` | Replaces the system prompt |
| `useStemCodeSystemPrompt()` / `withoutSystemPrompt()` | |
| `withThinkingMode(mode)` / `withThinkingEnabled(bool)` | Provider thinking settings |
| `withReasoningEffort("high")` | `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max` |
| `autoApproveTools()` | Approves every tool call |
| `resumeSession(sectionId)` | Continues a saved CLI conversation |
| `useInMemoryStorage()` | Nothing written to disk |
| `disableConversationPersistence()` / `disableEventLogging()` | |
| `withAppSurface(name)` / `enableProductTelemetry()` | |

A profile lists the tools it enables; tools not listed never run:

```ts
import { StemCodeBuildTools } from "stemcode-sdk";

builder.useProfile({
  name: "reviewer",
  systemPrompt: "Review code. Never edit files.",
  enabledTools: [StemCodeBuildTools.FileRead, StemCodeBuildTools.TextSearch],
  editMode: "readOnly",
});
```

## Events

Clients and agents are event emitters with the same events:

```ts
client.on("assistantMessageChunk", ({ text }) => process.stdout.write(text));
client.on("reasoning", ({ reasoningText }) => {});
client.on("statusMessage", ({ severity, message }) => {});
client.on("toolCallsStarted", ({ toolCalls }) => {});
client.on("toolResults", (batch) => {});
client.on("executionPlanUpdated", ({ displayText }) => {});
client.on("providerRetry", ({ displayText }) => {});
```

Agent events also carry `sessionId`. Slash commands run through
`client.runCommand("/help")`.

## Agents and sessions

```ts
const agent = await StemCodeClient.builder()
  .useAnthropic(key, "claude-sonnet-4-5")
  .withWorkspace(path)
  .buildAgent({ name: "assistant", description: "Answers questions." });

const session = await agent.createSession();
console.log((await agent.run("My name is Ada.", { session })).text);
console.log((await agent.run("What is my name?", { session })).text);

console.log((await agent.run("One-off question")).text);   // no session: a temporary one
```

`StemSession` has `id`, `agentId`, `metadata`, `turnCount`, `info` and
`setMetadata(key, value)`. A run returns a `StemResponse` with `text`,
`reasoning`, `usage`, `sessionId` and `turnResult`.

Sessions are independent: one agent can serve many at once.

## Run options, streaming and attachments

```ts
import { Attachments } from "stemcode-sdk";

await agent.run("Explain DI", {
  session,
  options: {
    modelId: "gpt-5-mini",
    reasoningEffort: "low",
    additionalInstructions: "Answer in one sentence.",
    onAssistantText: (text) => process.stdout.write(text),
    properties: { tenant: "acme" },   // visible to middleware and custom agents
  },
});

await agent.run("Describe this image", { attachments: [Attachments.fromFile("diagram.png")] });
await client.runTurn("Summarize", { attachments: [Attachments.fromText("notes.txt", "...")] });
```

## Typed output

`runTyped` asks for an answer matching a JSON Schema, validates it, asks the
model to fix answers that do not match, and parses the JSON. Pass `parse` to
validate or convert the value, for example with a zod schema.

```ts
const typed = await agent.runTyped<{ name: string; age: number }>(
  "Who wrote the first program?",
  {
    type: "object",
    properties: { name: { type: "string" }, age: { type: "integer" } },
    required: ["name", "age"],
  },
  { parse: (value) => Person.parse(value) },   // optional
);
console.log(typed.value.name, typed.response.usage);
```

When the answer still does not match after `maxStructuredOutputAttempts`,
`StemStructuredOutputError` is thrown with `responseText` and `errors`.

## Saving and resuming sessions

```ts
const text = await agent.serializeSession(session);     // portable JSON string
const restored = await agent.deserializeSession(text);
const branch = await agent.cloneSession(session);       // new id, independent copy

import { FileStemSessionStore, InMemoryStemSessionStore, StemSessionStore } from "stemcode-sdk";

const store = new FileStemSessionStore("sessions");
await agent.saveSession(session, store);
const again = await agent.loadSession(session.id, store);   // null when missing
await store.list(); await store.delete(session.id);

class RedisStore extends StemSessionStore {                 // any storage
  async save(sessionId: string, serializedSession: string) {}
  async load(sessionId: string) { return null; }
  async delete(sessionId: string) { return false; }
  async list() { return []; }
}
```

## Custom tools

```ts
import { tool, ToolResult } from "stemcode-sdk";

const weather = tool({
  name: "weather",
  description: "Current weather for a city.",
  schema: { type: "object", properties: { city: { type: "string" } }, required: ["city"] },
  handler: async (args, context) => ({ city: args.city, temp: 31 }),   // any JSON value, or a ToolResult
});

const agent = await builder
  .useProfile({ name: "weather", enabledTools: ["weather"] })
  .addTool(weather)
  .buildAgent();
```

- The `ToolContext` has `toolCallId`, `sessionId`, `workspacePath` and `executionPhase`.
- Return `ToolResult.success(...)`, `.error(...)`, `.invalidArguments(...)` or
  `.permissionDenied(...)` to set the status; a thrown error becomes an error result.
- `approvalMode: "requireApproval"` asks for approval before the tool runs.
- `new DynamicToolProvider([...])` with `addToolProvider(provider)` gives a tool
  set you can replace while agents run: `await provider.update([...])`.

## Tool approval

```ts
builder.useToolApproval(async (request) => {
  console.log(request.toolName, request.subjects, request.reason);
  return "allowOnce";   // PermissionApprovalChoice, or true / false
});
```

Choices: `allowOnce`, `allowForAgent`, `denyOnce`, `denyForAgent`.

## Interactive prompts

Tools such as `ask_question` ask the user. Without a handler, a run that needs
input throws `StemCodeInteractionRequiredError`.

```ts
builder.useInteractionHandler({
  provideSelection: (prompt) => prompt.defaultIndex,   // option index, -1 cancels
  provideText: async (prompt) => readLine(prompt.label), // text, null cancels
});
```

## MCP servers

```ts
builder.addMcpServer({ name: "files", command: "npx", args: ["-y", "@modelcontextprotocol/server-filesystem", "."] });
builder.addMcpServer({ name: "docs", url: "https://example.com/mcp", bearerTokenEnvVar: "DOCS_TOKEN" });
```

## Middleware

Four middleware kinds wrap a run. Each gets a context and a `next` function.

```ts
const agent = await builder
  .useAgentMiddleware(async (context, next) => {          // the whole run
    context.items.started = Date.now();
    context.request.prompt += "\nBe brief.";
    return next(context);
  })
  .useModelMiddleware(async (context, next) => {          // each provider call
    console.log(context.request.messages.length, "messages");
    return next(context);
  })
  .useToolMiddleware(async (context, next) => {           // each tool call
    if (context.toolCall.name === "shell_command") return context.deny("Shell is disabled here.");
    return next(context);
  })
  .useResponseMiddleware((context, response) => response.text.replace("secret", "***"))
  .buildAgent();

const wrapped = await anyAgent.asBuilder().useResponseMiddleware(redact).build();  // any agent, custom ones too
```

Agent middleware may return a `StemResponse` (or text) without calling `next`.

## Request hooks

```ts
builder.configureRequest((request) => {          // provider request, before it is sent
  request.systemPrompt += "\nAlways cite files.";
  return request;
});
builder.onRequestPrepared((meta) => console.log(meta.provider, meta.model, meta.toolCount));
```

## Bring your own model (chat client)

`useChatClient` sends every model call to a JavaScript function. It is the
JavaScript side of the .NET `IChatClient` interop: route to any model library, a
gateway, or a scripted fake for tests.

```ts
const agent = await StemCodeClient.builder()
  .useChatClient(async (request) => {              // ChatRequest: messages, tools, modelId
    const answered = request.messages.some((m) => m.toolResults.length > 0);
    if (!answered && request.tools.length > 0) {
      return { toolCalls: [{ name: "weather", arguments: { city: "Lahore" } }] };
    }
    return "It is 31 degrees.";                    // text or a ChatResponse
  }, "my-model")
  .buildAgent();
```

## Custom agents

Extend `StemAgentBase` to write an agent in JavaScript. It works everywhere a
built agent does: sessions, serialization, stores, middleware, workflows.

```ts
import { StemAgentBase, type CustomAgentSession, type StemRequest } from "stemcode-sdk";

class Counter extends StemAgentBase {
  constructor() { super({ name: "counter" }); }

  protected createSessionState() { return "0"; }            // saved with the session

  protected async runCore(request: StemRequest, session: CustomAgentSession) {
    session.state = String(Number(session.state) + 1);
    await session.emit("thinking... ");                     // streams to onAssistantText
    return `Run ${session.state}: ${request.prompt}`;
  }
}
```

## Workflows

Workflows connect steps into a graph. Steps run in rounds (supersteps); a
checkpoint is taken after each round.

```ts
import { StemExecutor, StemWorkflowBuilder, getOutput } from "stemcode-sdk";

const clean = StemExecutor.create("clean", (text: string) => text.trim());
const count = StemExecutor.create("count", (text: string) => text.length);
const review = StemExecutor.fromAgent(reviewerAgent, "review");              // text in, text out
const merge = StemExecutor.join("merge", (items) => ({ length: items[0], review: items[1] }));

const workflow = await new StemWorkflowBuilder("review")
  .addExecutor(clean)
  .addParallel(count, review)        // both get clean's output
  .addExecutor(merge)                // joins the parallel outputs
  .build();

const result = await workflow.run("  some diff  ", { onEvent: (event) => console.log(event.kind) });
console.log(result.status, getOutput(result));
```

Graphs can also be built with explicit edges, including loops and conditions:

```ts
new StemWorkflowBuilder("loop")
  .setStart(step)
  .addEdge(step, step, (value) => value < 5)
  .addEdge(step, done, (value) => value >= 5);

builder.addFanOut(source, a, b);
builder.addFanIn([a, b], merge);
```

A step function receives `(input, context)`. Values passed between steps are
JSON values. The `StemWorkflowContext` has `runId`, `executorId`, `superstep`,
and `sharedState` (string values shared by all steps and saved with
checkpoints).

**Human input and resuming.** `context.requestInput(key, prompt)` returns the
answer for `key`, or suspends the run when there is none. Resume later, even in
another process:

```ts
const approve = StemExecutor.create("approve", (draft: string, context) =>
  context.requestInput("approval", `Publish ${draft}?`) === "yes" ? draft : "rejected");

const result = await workflow.run("post", { checkpointStore: store });
if (result.status === "suspended") {
  console.log(result.pendingRequests[0].prompt);
  saved = await workflow.serializeCheckpoint(result.checkpoint);   // store anywhere
}

const checkpoint = await workflow.deserializeCheckpoint(saved);
const done = await workflow.resume(checkpoint, { approval: "yes" });
// or: workflow.resumeFromStore(result.runId, result.checkpoint.checkpointId, store, { approval: "yes" })
```

`InMemoryStemWorkflowCheckpointStore` keeps checkpoints in memory; extend
`StemWorkflowCheckpointStore` (`save`, `load`, `list`) for durable storage. Run
options also take `maxSupersteps` (default 100), `runId` and `signal`.

A failing step throws `StemWorkflowError` with `executorId` and `checkpoint`
(the last good checkpoint, so `resume` retries); the step's own error is its
`cause`.

## Observability

```ts
builder.withLogging((entry) => console.log(entry.level, entry.category, entry.message), "debug");
builder.withOpenTelemetryTracing((span) => console.log(span.name, span.durationMs));
```

Spans come from the `StemCode.Sdk` activity source (`ACTIVITY_SOURCE_NAME`).

## Discovery

```ts
import { listAgentProfiles, listModels } from "stemcode-sdk";

for (const profile of await listAgentProfiles(".")) console.log(profile.name, profile.description);
for (const model of await listModels({ provider: "openai", apiKey })) console.log(model.id);
```

## Cancellation

Every long call takes an `AbortSignal`:

```ts
import { StemCodeCanceledError } from "stemcode-sdk";

try {
  await agent.run("Long task", { session, signal: AbortSignal.timeout(10_000) });
} catch (error) {
  if (error instanceof StemCodeCanceledError) console.log("stopped");
}
```

## Errors

All SDK errors extend `StemCodeError` (`errorType`, `dotnetType`, `details`):

| Error | Thrown when |
| --- | --- |
| `StemStructuredOutputError` | A typed answer never matched its schema |
| `StemWorkflowError` | A workflow step failed |
| `StemCodeInteractionRequiredError` | A run needed user input and no handler was set |
| `StemCodeCanceledError` | The run was aborted |

An error thrown in your own callback (tool, model, middleware, step) comes back
to the caller as the original error object.

## Runtime path

The package loads its bundled `dotnet/StemCode.dll` by default. For local
development, point at any published StemCode SDK directory:

```powershell
$env:STEMCODE_DOTNET_PATH = "F:\Projects\GrowBitLabs\StemCode\js\dotnet"
```

You can also call `configureRuntime(path)` before first use, or pass
`runtimePath` to `StemCodeClient.builder(path)` or `new StemCodeClient({ ... })`.
The value may be a directory containing `StemCode.dll` or the full path to it.

`edge-js` must use CoreCLR for StemCode; the SDK sets `EDGE_USE_CORECLR=1` and
points `EDGE_APP_ROOT` at edge-js's own bootstrap folder when those variables
are not already set.

## Working from this repository

```powershell
cd js
npm install
npm run build
npm run build:dotnet
node .\examples\basic-chat.js "Explain this repository in one paragraph."
```

Tests use a scripted `useChatClient` model, so they need no network or API key:

```powershell
$env:STEMCODE_DOTNET_PATH = "$PWD\dotnet"
npm run test:live
```
