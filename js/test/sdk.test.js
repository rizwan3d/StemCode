// End-to-end tests for the JavaScript SDK against a real StemCode.dll.
//
// Model calls go to a scripted `useChatClient` handler, so no network or API
// key is needed. Build first (`npm run build`), then point STEMCODE_DOTNET_PATH
// at a published StemCode folder and run `node --test test/`.

const { test } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");

const skip = !process.env.STEMCODE_DOTNET_PATH && "STEMCODE_DOTNET_PATH is not set";
const sdk = require("..");
const {
  StemCodeClient,
  StemAgentBase,
  StemExecutor,
  StemWorkflowBuilder,
  StemWorkflowError,
  StemCodeCanceledError,
  StemSessionStore,
  InMemoryStemSessionStore,
  FileStemSessionStore,
  InMemoryStemWorkflowCheckpointStore,
  DynamicToolProvider,
  ToolResult,
  tool,
  getOutput,
  listAgentProfiles,
} = sdk;

const workspace = fs.mkdtempSync(path.join(os.tmpdir(), "stemcode-js-"));

const lastUserText = (request) => {
  const users = request.messages.filter((message) => message.role === "user");
  return users.length ? users[users.length - 1].text : "";
};
const echoModel = (request) => "echo:" + lastUserText(request);
const builder = (model = echoModel) =>
  StemCodeClient.builder().useChatClient(model, "fake-model").useInMemoryStorage().withWorkspace(workspace);

const toolCallingModel = (toolName) => (request) => {
  const results = request.messages.flatMap((message) => message.toolResults);
  if (results.length) {
    return "tool said " + results[results.length - 1].result;
  }
  return { toolCalls: [{ id: "call-1", name: toolName, arguments: { city: "Lahore" } }] };
};

// --- Client ------------------------------------------------------------------

test("client runs turns and streams events", { skip }, async () => {
  const client = builder().build();
  const chunks = [];
  client.on("assistantMessageChunk", (chunk) => chunks.push(chunk.text));
  const session = await client.initialize();
  assert.equal(session.modelId, "fake-model");
  const result = await client.runTurn("hello");
  assert.equal(result.responseText, "echo:hello");
  assert.equal(chunks.join(""), "echo:hello");
  await client.dispose();
});

test("legacy options constructor still works", { skip }, async () => {
  const client = new StemCodeClient({ provider: "ollama", model: "llama3", workspace });
  assert.ok(client);
  await client.dispose();
});

test("request hooks and observability callbacks", { skip }, async () => {
  const seen = [];
  const prepared = [];
  const logs = [];
  const model = (request) => {
    const system = request.messages.filter((message) => message.role === "system");
    return "system=" + (system.length ? system[0].text : "");
  };
  const client = builder(model)
    .withSystemPrompt("original")
    .configureRequest((request) => {
      seen.push(request.systemPrompt);
      request.systemPrompt = "rewritten";
      return request;
    })
    .onRequestPrepared((metadata) => prepared.push(metadata))
    .withLogging((entry) => logs.push(entry), "trace")
    .withOpenTelemetryTracing(() => undefined)
    .withReasoningEffort("low")
    .build();
  await client.initialize();
  assert.equal((await client.runTurn("hi")).responseText, "system=rewritten");
  assert.equal(seen[0], "original");
  assert.equal(prepared[0].model, "fake-model");
  await client.dispose();
});

// --- Agents and sessions -------------------------------------------------------

test("agent sessions serialize, clone and use stores", { skip }, async () => {
  const agent = await builder().buildAgent({ name: "echo" });
  const session = await agent.createSession();
  assert.equal((await agent.run("one", { session })).text, "echo:one");
  assert.equal((await agent.run("two", { session })).text, "echo:two");
  assert.equal(session.turnCount, 2);

  const copy = await agent.deserializeSession(await agent.serializeSession(session));
  assert.equal(copy.id, session.id);

  const clone = await agent.cloneSession(session);
  assert.notEqual(clone.id, session.id);

  await session.setMetadata("owner", "me");
  for (const store of [new InMemoryStemSessionStore(), new FileStemSessionStore(path.join(workspace, "sessions"))]) {
    await agent.saveSession(session, store);
    assert.deepEqual(await store.list(), [session.id]);
    const loaded = await agent.loadSession(session.id, store);
    assert.equal(loaded.metadata.owner, "me");
  }

  class MapStore extends StemSessionStore {
    items = new Map();
    save(id, text) { this.items.set(id, text); }
    load(id) { return this.items.get(id) ?? null; }
    delete(id) { return this.items.delete(id); }
    list() { return [...this.items.keys()]; }
  }
  const custom = new MapStore();
  await agent.saveSession(session, custom);
  assert.equal((await agent.loadSession(session.id, custom)).id, session.id);
});

test("streaming run options and typed output", { skip }, async () => {
  const agent = await builder(() => '{"name":"Ada","age":36}').buildAgent();
  const streamed = [];
  const response = await agent.run("hi", { options: { onAssistantText: (text) => streamed.push(text) } });
  assert.equal(streamed.join(""), response.text);

  const typed = await agent.runTyped("who?", {
    type: "object",
    properties: { name: { type: "string" }, age: { type: "integer" } },
    required: ["name", "age"],
  });
  assert.deepEqual(typed.value, { name: "Ada", age: 36 });
});

test("agent, model and response middleware", { skip }, async () => {
  const order = [];
  const agent = await builder()
    .useAgentMiddleware(async (context, next) => {
      order.push("agent");
      context.request.prompt = context.request.prompt + "!";
      return next(context);
    })
    .useModelMiddleware(async (context, next) => {
      order.push("model");
      return next(context);
    })
    .useResponseMiddleware((context, response) => ({ ...response, text: response.text.toUpperCase() }))
    .buildAgent();
  assert.equal((await agent.run("hi")).text, "ECHO:HI!");
  assert.deepEqual(order, ["agent", "model"]);
});

test("custom tool with approval and tool middleware", { skip }, async () => {
  const calls = [];
  const approvals = [];
  const audited = [];
  const weather = tool({
    name: "weather",
    description: "Weather for a city.",
    schema: { type: "object", properties: { city: { type: "string" } } },
    approvalMode: "requireApproval",
    handler: (args, context) => {
      calls.push([args, context.toolCallId]);
      return { city: args.city, temp: 31 };
    },
  });
  const agent = await builder(toolCallingModel("weather"))
    .useProfile({ name: "weather", enabledTools: ["weather"] })
    .addTool(weather)
    .useToolApproval((request) => {
      approvals.push(request.toolName);
      return "allowOnce";
    })
    .useToolMiddleware((context, next) => {
      audited.push(context.toolCall.name);
      return next(context);
    })
    .buildAgent();
  const response = await agent.run("weather please");
  assert.deepEqual(calls[0][0], { city: "Lahore" });
  assert.deepEqual(approvals, ["weather"]);
  assert.deepEqual(audited, ["weather"]);
  assert.match(response.text, /31/);
});

test("tool middleware can deny", { skip }, async () => {
  const ran = [];
  const probe = tool({ name: "probe", description: "Probe.", handler: () => { ran.push(1); return ToolResult.success("ran"); } });
  const agent = await builder(toolCallingModel("probe"))
    .useProfile({ name: "probe", enabledTools: ["probe"] })
    .addTool(probe)
    .autoApproveTools()
    .useToolMiddleware((context) => context.deny("not here"))
    .buildAgent();
  const response = await agent.run("try it");
  assert.deepEqual(ran, []);
  assert.match(response.text, /not here/);
});

test("callback errors keep their type", { skip }, async () => {
  class Boom extends Error {}
  const agent = await builder(() => { throw new Boom("model exploded"); }).buildAgent();
  await assert.rejects(agent.run("hi"), (error) => error instanceof Boom && error.message === "model exploded");
});

test("dynamic tool provider and slash commands", { skip }, async () => {
  const provider = new DynamicToolProvider([tool({ name: "a", description: "A.", handler: () => "a" })]);
  const client = builder().addToolProvider(provider).build();
  await client.initialize();
  await provider.update([tool({ name: "b", description: "B.", handler: () => "b" })]);
  const result = await client.runCommand("/help");
  assert.ok(result.command.message);
  assert.equal(result.command.exitRequested, false);
  await client.dispose();
});

test("cancellation with AbortSignal", { skip }, async () => {
  const controller = new AbortController();
  const agent = await builder(async () => {
    controller.abort();
    await new Promise((resolve) => setTimeout(resolve, 2000));
    return "late";
  }).buildAgent();
  await assert.rejects(agent.run("hi", { signal: controller.signal }), StemCodeCanceledError);
});

// --- Custom agents ---------------------------------------------------------------

test("custom agent with state, clone and middleware", { skip }, async () => {
  class Counter extends StemAgentBase {
    constructor() { super({ name: "counter" }); }
    createSessionState() { return "0"; }
    async runCore(request, session) {
      session.state = String(Number(session.state) + 1);
      await session.emit("n=");
      return `n=${session.state} ${request.prompt}`;
    }
  }
  const agent = new Counter();
  const session = await agent.createSession();
  const streamed = [];
  assert.equal((await agent.run("a", { session, options: { onAssistantText: (t) => streamed.push(t) } })).text, "n=1 a");
  assert.deepEqual(streamed, ["n="]);
  const clone = await agent.cloneSession(session);
  assert.equal((await agent.run("b", { session: clone })).text, "n=2 b");
  assert.equal((await agent.run("c", { session })).text, "n=2 c");

  const wrapped = await agent.asBuilder().useResponseMiddleware((context, response) => response.text + "?").build();
  assert.equal((await wrapped.run("d")).text, "n=1 d?");
});

// --- Workflows -------------------------------------------------------------------

test("workflow with parallel steps, join and agent step", { skip }, async () => {
  const shout = await builder((request) => lastUserText(request).toUpperCase()).buildAgent({ name: "shout" });
  const clean = StemExecutor.create("clean", (text) => text.trim());
  const count = StemExecutor.create("count", (text) => text.length);
  const loud = StemExecutor.fromAgent(shout, "shout");
  const merge = StemExecutor.join("merge", (items) => ({ length: items[0], loud: items[1] }));
  const workflow = await new StemWorkflowBuilder("review").addExecutor(clean).addParallel(count, loud).addExecutor(merge).build();

  const events = [];
  const result = await workflow.run("  diff text  ", { onEvent: (event) => events.push(event) });
  assert.equal(result.status, "completed");
  assert.deepEqual(getOutput(result), { length: 9, loud: "DIFF TEXT" });
  assert.ok(events.some((event) => event.kind === "executorCompleted"));
});

test("workflow loops with conditions and shared state", { skip }, async () => {
  const bump = StemExecutor.create("bump", (value, context) => {
    context.sharedState.visits = String(Number(context.sharedState.visits ?? "0") + 1);
    return value + 1;
  });
  const done = StemExecutor.create("done", (value, context) => `reached ${value} after ${context.sharedState.visits}`);
  const workflow = await new StemWorkflowBuilder("loop")
    .setStart(bump)
    .addEdge(bump, bump, (value) => value < 5)
    .addEdge(bump, done, (value) => value >= 5)
    .build();
  assert.equal(getOutput(await workflow.run(0)), "reached 5 after 5");
});

test("workflow suspends and resumes from checkpoints and stores", { skip }, async () => {
  const build = () =>
    new StemWorkflowBuilder("approval")
      .addExecutor(
        StemExecutor.create("approve", (draft, context) => (context.requestInput("approval", `Publish ${draft}?`) === "yes" ? draft : "rejected")),
      )
      .build();

  const workflow = await build();
  const store = new InMemoryStemWorkflowCheckpointStore();
  const first = await workflow.run("post", { checkpointStore: store });
  assert.equal(first.status, "suspended");
  assert.equal(first.pendingRequests[0].prompt, "Publish post?");

  const saved = await workflow.serializeCheckpoint(first.checkpoint);
  const other = await build();
  const resumed = await other.resume(await other.deserializeCheckpoint(saved), { approval: "yes" });
  assert.equal(getOutput(resumed), "post");

  const fromStore = await workflow.resumeFromStore(first.runId, first.checkpoint.checkpointId, store, { approval: "no" });
  assert.equal(getOutput(fromStore), "rejected");
});

test("workflow errors carry checkpoint and cause", { skip }, async () => {
  const failing = StemExecutor.create("fail", () => { throw new RangeError("bad step"); });
  const workflow = await new StemWorkflowBuilder("broken").addExecutor(failing).build();
  await assert.rejects(workflow.run(1), (error) => {
    assert.ok(error instanceof StemWorkflowError);
    assert.equal(error.executorId, "fail");
    assert.ok(error.checkpoint);
    assert.ok(error.cause instanceof RangeError);
    return true;
  });
});

// --- Discovery -----------------------------------------------------------------

test("lists agent profiles", { skip }, async () => {
  const profiles = await listAgentProfiles();
  assert.ok(profiles.some((profile) => profile.name === "build"));
});
