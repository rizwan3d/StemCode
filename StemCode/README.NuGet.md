# StemCode

`StemCode` provides the core libraries and application services behind StemCode, a local AI coding agent built for repository-aware development workflows.

- Repository: https://github.com/rizwan3d/StemCode
- Documentation: https://github.com/rizwan3d/StemCode/blob/master/docs/documentation.md
- Releases: https://github.com/rizwan3d/StemCode/releases/latest

If you want the end-user command-line experience, install the `stemcode` CLI from the release installers:

- macOS / Linux: `curl -fsSL https://raw.githubusercontent.com/rizwan3d/StemCode/master/scripts/install.sh | bash`
- Windows PowerShell: `irm https://raw.githubusercontent.com/rizwan3d/StemCode/master/scripts/install.ps1 | iex`

See the [releases page](https://github.com/rizwan3d/StemCode/releases/latest) for all download options.

## Embed the SDK

The `StemCode.Sdk` namespace lets you drive the coding agent from your own
application (an app builder, a server, a bot, automation) without implementing
the interactive console UI. Configure a provider and model with the fluent
builder, then run turns and subscribe to progress events. Provider credentials
are held in memory only — embedding the SDK never touches the machine-wide
StemCode configuration.

```csharp
using StemCode.Sdk;

await using StemCodeClient client = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")   // or UseOpenAi / UseOllama / UseOpenAiCompatible / ...
    .UseBuildTool()                            // full coding-agent tool bundle
    .WithWorkspace("/path/to/repo")
    .AutoApproveTools()                          // for trusted / sandboxed automation
    .Build();

// Surface progress in your UI (final answer is still returned from RunTurnAsync).
client.AssistantMessageChunkReceived += (_, e) => Console.Write(e.Text);
client.ToolCallsStarted += (_, e) => Console.WriteLine($"Running {e.ToolCalls.Count} tool(s)...");
client.StatusMessage   += (_, e) => Console.WriteLine($"[{e.Severity}] {e.Message}");

await client.InitializeAsync();
ConversationTurnResult result = await client.RunTurnAsync("Build a TODO app");
Console.WriteLine(result.ResponseText);
```

SDK clients are tool-free by default. Omitting `UseBuildTool()` selects the
neutral `sdk` profile: it has no tools, coding-agent instructions, workspace
context, MCP tools, or custom tools. `WithoutTools()` and `WithoutProfile()`
make that choice explicit and can reset a previously selected profile.

SDK clients start with no configured base system prompt. `WithSystemPrompt(...)`
and `WithExactSystemPrompt(...)` send the supplied prompt without StemCode
identity/profile/workspace composition. Opt into StemCode's coding-agent prompt
with `UseStemCodeSystemPrompt()`:

```csharp
await using StemCodeClient client = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")
    .WithoutTools()
    .WithExactSystemPrompt("You are a clinical note generator.")
    .WithThinkingEnabled(false)
    .WithReasoningEffort(ReasoningEffort.None)
    .UseInMemoryStorage()
    .Build();

await using StemCodeClient stemCodePromptClient = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")
    .UseStemCodeSystemPrompt()
    .Build();
```

Use `UseProfile(new AgentProfile { ... })` for a programmatic profile. The
builder also exposes `ConfigureRequest(...)` for final request transforms and
`OnRequestPrepared(...)` for safe prompt-free diagnostics (provider, endpoint,
model, tool count, reasoning effort, and thinking mode). For sensitive or
ephemeral workloads, use `UseInMemoryStorage()`, or the narrower
`DisableConversationPersistence()` and `DisableEventLogging()` switches.

SDK observability is opt-in. Configure logging with the standard
`Microsoft.Extensions.Logging` builder, enable tracing with
`WithOpenTelemetryTracing()`, and export spans by subscribing to
`StemCodeObservability.ActivitySourceName` from your OpenTelemetry setup.
Built-in anonymous product telemetry is disabled for SDK clients unless you
call `EnableProductTelemetry()`.

```csharp
using Microsoft.Extensions.Logging;
using StemCode.Sdk;

await using StemCodeClient client = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")
    .WithLogging(logging => logging.AddConsole())
    .WithOpenTelemetryTracing()
    .Build();

// In your OpenTelemetry tracer provider:
// builder.AddSource(StemCodeObservability.ActivitySourceName);
```

```csharp
using StemCode.Sdk;

await using StemCodeClient client = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")
    .Build();

client.AssistantMessageChunkReceived += (_, e) => Console.Write(e.Text);

await client.InitializeAsync();
ConversationTurnResult result = await client.RunTurnAsync("Explain dependency injection in C#.");
Console.WriteLine(result.ResponseText);
```

Build a simple conversation loop by initializing once, then calling
`RunTurnAsync` for each user message. Reusing the same client keeps the session
history alive between turns.

```csharp
using StemCode.Sdk;

await using StemCodeClient client = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")
    .UseBuildTool()
    .WithWorkspace("/path/to/repo")
    .Build();

client.AssistantMessageChunkReceived += (_, e) => Console.Write(e.Text);
client.ToolCallsStarted += (_, e) => Console.WriteLine($"Running {e.ToolCalls.Count} tool(s)...");

await client.InitializeAsync();

while (true)
{
    Console.Write("> ");
    string? prompt = Console.ReadLine();

    if (string.IsNullOrWhiteSpace(prompt) ||
        prompt.Equals("exit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    Console.WriteLine();
    await client.RunTurnAsync(prompt);
    Console.WriteLine();
}
```

Extend it with your own tools and services:

```csharp
StemCodeClient client = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey)
    .UseBuildTool()                            // alternative to Semantic Kernel-style tool orchestration
    .AddTool(new MyDeployTool())                 // custom ITool the agent can call
    .AddMcpServer(new BackendMcpServerConfiguration("docs") { Url = "https://..." })
    .ConfigureServices(services => { /* override or add any DI service */ })
    .Build();
```

The CLI and desktop apps continue to use the same core through their existing
entry points; the SDK is an additive layer on top.

## Agents and sessions

`builder.BuildAgent()` returns an `IStemAgent`. Each session runs on its own
client, so sessions are independent and can run at the same time. Pass a
`StemRunOptions` on a `StemRequest` to change the model, reasoning effort,
thinking or instructions for one run.

```csharp
using StemCode.Sdk;

IStemAgent agent = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")
    .BuildAgent(name: "reviewer");

StemSession session = await agent.CreateSessionAsync();
StemResponse first = await agent.RunAsync("Summarize this diff: ...", session);

StemResponse second = await agent.RunAsync(
    new StemRequest("Now list the risks.")
    {
        Options = new StemRunOptions { ReasoningEffort = ReasoningEffort.High }
    },
    session);

Console.WriteLine(second.Text);       // also: Reasoning, Usage, SessionId
```

Write your own agent by deriving from `StemAgentBase` and implementing
`CreateSessionAsync` and `RunCoreAsync`. Override `SerializeSessionStateAsync`
and `RestoreSessionAsync` to support saving its sessions.

### Typed output

`RunAsync<T>` builds a JSON Schema from your type, checks the answer against
it, asks the model to fix an answer that does not match (up to
`StemRunOptions.MaxStructuredOutputAttempts`, default 3), and returns `T`. If
the answer still does not match, it throws `StemStructuredOutputException`.

```csharp
using System.Text.Json.Serialization;

public sealed record BugReport(string Title, string Severity, string[] Files);

[JsonSerializable(typeof(BugReport))]
internal partial class AppJson : JsonSerializerContext;

StemResponse<BugReport> report = await agent.RunAsync(
    new StemRequest("Describe the bug in the attached log."),
    AppJson.Default.BugReport);

Console.WriteLine(report.Value.Severity);
```

### Saving and resuming sessions

Export a session to a string with `SerializeSessionAsync`, restore it with
`DeserializeSessionAsync` (also in a new process), or copy it with
`CloneSessionAsync`. Session stores keep the serialized text for you:
`InMemoryStemSessionStore`, `FileStemSessionStore`, or your own
`IStemSessionStore`.

```csharp
var store = new FileStemSessionStore("./sessions");

await agent.SaveSessionAsync(session, store);

// Later, possibly in another process:
StemSession? restored = await agent.LoadSessionAsync(session.Id, store);
StemSession branch = await agent.CloneSessionAsync(restored!);
```

## Middleware

Middleware wraps the agent run, each model call, each tool call, or the final
response. Register it on the builder:

```csharp
IStemAgent agent = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")
    .UseBuildTool()
    .UseAgentMiddleware(async (context, next) =>
    {
        Console.WriteLine($"Run: {context.Request.Prompt}");
        return await next(context);
    })
    .UseModelMiddleware(async (context, next) =>
    {
        // Inspect or change context.Request before the provider call.
        return await next(context);
    })
    .UseToolMiddleware(async (context, next) =>
        context.ToolCall.Name == "file_delete"
            ? context.Deny("Deleting files is disabled here.")
            : await next(context))
    .UseResponseMiddleware((context, response) =>
        ValueTask.FromResult(response with { Text = response.Text.Trim() }))
    .BuildAgent();
```

Agent and response middleware also work on any `IStemAgent`, including your own
`StemAgentBase` subclasses, through `agent.AsBuilder()`:

```csharp
IStemAgent wrapped = myAgent.AsBuilder()
    .UseAgentMiddleware(async (context, next) => await next(context))
    .Build();
```

## Tool approval

By default, tool calls that need approval show an interactive prompt.
`UseToolApproval` hands that decision to your code:

```csharp
using StemCode.Application.Models;

IStemAgent agent = StemCodeClient.CreateBuilder()
    .UseAnthropic(apiKey, "claude-opus-4-8")
    .UseBuildTool()
    .UseToolApproval((request, cancellationToken) =>
        ValueTask.FromResult(request.ToolName == "file_read"
            ? PermissionApprovalChoice.AllowOnce
            : PermissionApprovalChoice.DenyOnce))
    .BuildAgent();
```

The handler receives the tool name, kind, tags, subjects and reason, and returns
`AllowOnce`, `AllowForAgent`, `DenyOnce` or `DenyForAgent`.

## Workflows

`StemWorkflowBuilder` connects typed steps (`StemExecutor`) into a workflow.
`AddExecutor` adds a sequential stage and `AddParallel` a concurrent one; the
next `AddExecutor` after `AddParallel` receives all of their outputs. Agents
become steps with `StemExecutor.FromAgent`. Edge types are checked when you
add the edge, not at run time.

```csharp
using StemCode.Sdk;

StemExecutor<string, string> clean =
    StemExecutor.Create<string, string>("clean", text => text.Trim());

StemWorkflow workflow = new StemWorkflowBuilder("review")
    .AddExecutor(clean)
    .AddParallel(
        StemExecutor.FromAgent(securityAgent, "security"),
        StemExecutor.FromAgent(styleAgent, "style"))
    .AddExecutor(StemExecutor.Join<string, string>("merge",
        (reviews, context, ct) => ValueTask.FromResult(string.Join("\n\n", reviews))))
    .Build();

StemWorkflowRunResult result = await workflow.RunAsync("  diff text  ");
Console.WriteLine(result.GetOutput<string>());
```

For general graphs, use `SetStart`, `AddEdge` (with an optional condition),
`AddFanOut` and `AddFanIn`. Edges can point back to earlier steps to form
loops; `StemWorkflowRunOptions.MaxSupersteps` (default 100) caps the run.

### Checkpoints and outside input

The workflow saves a checkpoint after every round. Pass a
`StemWorkflowRunOptions.CheckpointStore` to keep them, and resume with
`ResumeAsync`. A step can pause the run to wait for outside input by calling
`context.RequestInput(key, prompt)`; the run then returns
`StemWorkflowRunStatus.Suspended` with the pending requests.

```csharp
StemExecutor<string, string> approve = StemExecutor.Create<string, string>(
    "approve",
    (draft, context, ct) =>
    {
        string answer = context.RequestInput("approval", $"Publish this?\n{draft}");
        return ValueTask.FromResult(answer == "yes" ? draft : "rejected");
    });

StemWorkflowRunResult run = await workflow.RunAsync(input);

if (run.Status == StemWorkflowRunStatus.Suspended)
{
    string serialized = workflow.SerializeCheckpoint(run.Checkpoint);
    // ... collect the answer, possibly in another process ...
    run = await workflow.ResumeAsync(
        workflow.DeserializeCheckpoint(serialized),
        new Dictionary<string, string> { ["approval"] = "yes" });
}
```

## Microsoft.Extensions.AI interop

`UseChatClient` sends every model call through a Microsoft.Extensions.AI
`IChatClient` instead of a built-in provider, so any client from that ecosystem,
with its own caching, telemetry or rate limiting, can drive the agent. Tool
calls, streaming, reasoning and usage are mapped both ways. The model is the
`modelId` you pass, else the client's default model.

```csharp
using Microsoft.Extensions.AI;

IChatClient chatClient = /* any IChatClient */;

IStemAgent agent = StemCodeClient.CreateBuilder()
    .UseChatClient(chatClient, modelId: "my-model")
    .UseBuildTool()
    .BuildAgent();
```

## builder capabilities

### Provider configuration
- UseAnthropic
- UseOpenAi
- UseGoogleAiStudio
- UseOpenRouter
- UseDeepSeek
- UseGroq
- UseCerebras
- UseOllama
- UseLmStudio
- UseOpenAiCompatible
- UseProvider
- UseChatClient
### Agent configuration
- WithModel
- WithWorkspace
- WithProfile
- UseProfile
- WithoutProfile
- WithoutTools
- UseBuildTool
- WithThinkingMode
- WithThinkingEnabled
- WithReasoningEffort
- WithSystemPrompt
- WithExactSystemPrompt
- UseStemCodeSystemPrompt
- WithoutSystemPrompt
### Session and persistence
- ResumeSession
- UseInMemoryStorage
- DisableConversationPersistence
- DisableEventLogging
### Extensibility
- ConfigureRequest
- OnRequestPrepared
- AddTool(ITool)
- AddTool(Func<IServiceProvider, ITool>)
- AddToolProvider(IDynamicToolProvider)
- AddMcpServer
- ConfigureServices
- UseInteractionHandler
- UseToolApproval
### Middleware
- UseAgentMiddleware
- UseModelMiddleware
- UseToolMiddleware
- UseResponseMiddleware
### Observability
- WithLogging
- WithOpenTelemetryTracing
- EnableProductTelemetry
### Construction
- Build
- BuildAgent
