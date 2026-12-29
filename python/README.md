# StemCode Python SDK

`stemcode-sdk` runs StemCode agents from Python. It loads the .NET
`StemCode.Sdk` in-process through [`pythonnet`](https://pythonnet.github.io/),
so every feature of the .NET SDK is available with Python names: providers,
agents and sessions, typed output, middleware, custom tools, tool approval,
MCP servers, workflows with checkpoints, observability and more.

Model calls, tools, middleware and workflow steps can all be written in Python;
StemCode calls them back while it runs.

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
- [Threads](#threads)
- [Runtime path](#runtime-path)
- [Tests](#tests)

## Requirements

- Python 3.10 or newer
- A .NET runtime that can run the StemCode target framework (.NET 10)

## Install

Published package: <https://pypi.org/project/stemcode-sdk/>

```powershell
pip install stemcode-sdk
```

From this repository:

```powershell
cd python
py -3.12 -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -e .
```

The example reads its provider settings from the environment:

```powershell
$env:STEMCODE_PROVIDER = "openai"
$env:STEMCODE_API_KEY = "PASTE_NEW_ROTATED_KEY_HERE"
$env:STEMCODE_MODEL = "gpt-5"
python .\examples\basic_chat.py "Explain this repository in one paragraph."
```

## Quick start

```python
from stemcode import StemCodeClient

with (
    StemCodeClient.builder()
    .use_openai("PASTE_NEW_ROTATED_KEY_HERE", "gpt-5")
    .use_build_tool()
    .with_workspace(r"F:\Projects\MyApp")
    .auto_approve_tools()
    .build()
) as client:
    client.on_assistant_message_chunk(print, end="")
    session = client.initialize()
    print(f"Using {session.provider_name} / {session.model_id}")

    result = client.run_turn("Summarize the SDK entry points.")
    print(result.response_text)
```

`StemCodeClient` is the interactive, single-conversation client (turns, slash
commands, events). For applications, use agents: `build_agent()` gives a
`StemAgent` with explicit sessions, run options, typed output and middleware.

All calls are synchronous; the wrapper waits on the .NET tasks for you.

## Providers

| Method | Notes |
| --- | --- |
| `use_anthropic(api_key, model=None)` | |
| `use_openai(api_key, model=None, transport="chatCompletions")` | `transport`: `chatCompletions`, `responses`, `auto` (`OpenAiTransport`) |
| `use_google_ai_studio(api_key, model=None)` | |
| `use_openrouter(api_key, model=None)` | |
| `use_deepseek(api_key, model=None)` | |
| `use_groq(api_key, model=None)` | |
| `use_cerebras(api_key, model=None)` | |
| `use_ollama(base_url=None, model=None)` | Local Ollama, no key |
| `use_lm_studio(base_url=None, model=None)` | Local LM Studio, no key |
| `use_openai_compatible(base_url, api_key, model=None)` | Any OpenAI-compatible endpoint |
| `use_provider(provider_kind, base_url=None, api_key=None, model=None, openai_transport=...)` | Explicit provider profile, for example `ollamaCloud` |
| `use_chat_client(handler, model_id=None)` | Your own Python model function (see [chat client](#bring-your-own-model-chat-client)) |

`with_model(model_id)` changes the model after the provider is chosen.

## Builder options

| Method | What it does |
| --- | --- |
| `with_workspace(path)` | Folder the agent works in |
| `use_build_tool()` | Coding agent with the full build tool set (`StemCodeBuildTools.all()`) |
| `with_profile(name)` | Built-in or workspace agent profile by name |
| `use_profile(AgentProfile(...))` | Profile defined in code (tools, prompt, edit and shell modes) |
| `without_profile()` / `without_tools()` | Plain chat, no tools |
| `with_system_prompt(text)` | Adds to the StemCode system prompt |
| `with_exact_system_prompt(text)` | Replaces the system prompt |
| `use_stemcode_system_prompt()` / `without_system_prompt()` | |
| `with_thinking_mode(mode)` / `with_thinking_enabled(bool)` | Provider thinking settings |
| `with_reasoning_effort(ReasoningEffort.HIGH)` | `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max` |
| `auto_approve_tools()` | Approves every tool call |
| `resume_session(section_id)` | Continues a saved CLI conversation |
| `use_in_memory_storage()` | Nothing written to disk |
| `disable_conversation_persistence()` / `disable_event_logging()` | |
| `with_app_surface(name)` / `enable_product_telemetry()` | |

An `AgentProfile` lists the tools it enables; tools not listed never run:

```python
from stemcode import AgentProfile, StemCodeBuildTools

builder.use_profile(AgentProfile(
    name="reviewer",
    system_prompt="Review code. Never edit files.",
    enabled_tools=[StemCodeBuildTools.FILE_READ, StemCodeBuildTools.TEXT_SEARCH],
    edit_mode="readOnly",
))
```

## Events

Clients and agents raise the same events:

```python
client.on_assistant_message_chunk(print, end="")
client.on_reasoning(lambda text: ...)
client.on_status(lambda severity, message: ...)
client.on_tool_calls_started(lambda calls: ...)       # list[ToolCall]
client.on_tool_results(lambda batch: ...)             # ToolExecutionBatchResult
client.on_execution_plan_updated(lambda text: ...)
client.on_provider_retry(lambda text: ...)

client.on("statusMessage", lambda payload: ...)       # raw dict; agent events carry "sessionId"
```

Slash commands run through `client.run_command("/help")`.

## Agents and sessions

```python
agent = (
    StemCodeClient.builder()
    .use_anthropic(key, "claude-sonnet-4-5")
    .with_workspace(path)
    .build_agent(name="assistant", description="Answers questions.")
)

session = agent.create_session()
print(agent.run("My name is Ada.", session).text)
print(agent.run("What is my name?", session).text)

print(agent.run("One-off question").text)   # no session: a temporary one
```

`StemSession` has `id`, `agent_id`, `metadata`, `turn_count`, `info` and
`set_metadata(key, value)`. A run returns a `StemResponse` with `text`,
`reasoning`, `usage`, `session_id` and `turn_result`.

Sessions are independent: one agent can serve many at once.

## Run options, streaming and attachments

```python
from stemcode import Attachment, StemRequest, StemRunOptions

options = StemRunOptions(
    model_id="gpt-5-mini",
    reasoning_effort="low",
    additional_instructions="Answer in one sentence.",
    on_assistant_text=lambda text: print(text, end=""),
    properties={"tenant": "acme"},   # visible to middleware and custom agents
)
agent.run("Explain DI", session, options=options)

agent.run(StemRequest("Describe this image", [Attachment.from_file("diagram.png")]))
client.run_turn("Summarize", attachments=[Attachment.from_text("notes.txt", "...")])
```

## Typed output

`run_typed` asks for an answer matching a JSON Schema, validates it, asks the
model to fix answers that do not match, and parses it into your type. The type
may be a dataclass, a pydantic model, a `TypedDict`, a typing annotation such as
`list[int]`, or a JSON Schema dict.

```python
from dataclasses import dataclass

@dataclass
class Person:
    name: str
    age: int

typed = agent.run_typed("Who wrote the first program?", Person)
print(typed.value.name, typed.response.usage)
```

When the answer still does not match after `max_structured_output_attempts`,
`StemStructuredOutputError` is raised with `response_text` and `errors`.

## Saving and resuming sessions

```python
text = agent.serialize_session(session)          # portable JSON string
restored = agent.deserialize_session(text)
branch = agent.clone_session(session)            # new id, independent copy

from stemcode import FileStemSessionStore, InMemoryStemSessionStore, StemSessionStore

store = FileStemSessionStore("sessions")
agent.save_session(session, store)
again = agent.load_session(session.id, store)    # None when missing
store.list(); store.delete(session.id)

class RedisStore(StemSessionStore):              # any storage
    def save(self, session_id, serialized_session): ...
    def load(self, session_id): ...
    def delete(self, session_id): ...
    def list(self): ...
```

## Custom tools

```python
from stemcode import AgentProfile, Tool, ToolResult, tool

@tool(description="Current weather for a city.",
      schema={"type": "object", "properties": {"city": {"type": "string"}}, "required": ["city"]})
def weather(args, context):
    return {"city": args["city"], "temp": 31}      # any JSON value, or a ToolResult

agent = (
    builder
    .use_profile(AgentProfile(name="weather", enabled_tools=["weather"]))
    .add_tool(weather)
    .build_agent()
)
```

- A handler takes `(arguments)` or `(arguments, context)`; the `ToolContext`
  has `tool_call_id`, `session_id`, `workspace_path` and `execution_phase`.
- Return `ToolResult.success(...)`, `.error(...)`, `.invalid_arguments(...)` or
  `.permission_denied(...)` to set the status; an exception becomes an error result.
- `Tool(..., approval_mode="requireApproval")` asks for approval before it runs.
- `DynamicToolProvider([...])` with `add_tool_provider(provider)` gives a tool
  set you can replace while agents run: `provider.update([...])`.

## Tool approval

```python
from stemcode import PermissionApprovalChoice

def approve(request):              # ToolApprovalRequest
    print(request.tool_name, request.subjects, request.reason)
    return PermissionApprovalChoice.ALLOW_ONCE   # or True / False

builder.use_tool_approval(approve)
```

Choices: `ALLOW_ONCE`, `ALLOW_FOR_AGENT`, `DENY_ONCE`, `DENY_FOR_AGENT`.

## Interactive prompts

Tools such as `ask_question` ask the user. Without a handler, a run that needs
input raises `StemCodeInteractionRequiredError`.

```python
from stemcode import InteractionHandler

class Console(InteractionHandler):
    def provide_selection(self, prompt):   # SelectionPrompt: title, options, default_index
        return prompt.default_index        # option index, -1 cancels
    def provide_text(self, prompt):        # TextPrompt: label, default_value, is_secret
        return input(prompt.label + ": ")  # None cancels

builder.use_interaction_handler(Console())
```

## MCP servers

```python
from stemcode import McpServerConfiguration

builder.add_mcp_server(McpServerConfiguration(name="files", command="npx",
                                              args=["-y", "@modelcontextprotocol/server-filesystem", "."]))
builder.add_mcp_server(McpServerConfiguration(name="docs", url="https://example.com/mcp",
                                              bearer_token_env_var="DOCS_TOKEN"))
```

## Middleware

Four middleware kinds wrap a run. Each gets a context and a `next_` function.

```python
def timing(context, next_):                     # agent: the whole run
    context.items["started"] = time.time()
    context.request.options = StemRunOptions(additional_instructions="Be brief.")
    return next_(context)

def model_log(context, next_):                  # model: each provider call
    print(len(context.request["messages"]), "messages")
    return next_(context)                       # context.request is the provider request dict

def guard(context, next_):                      # tool: each tool call
    if context.tool_call.name == "shell_command":
        return context.deny("Shell is disabled here.")
    return next_(context)

def redact(context, response):                  # response: the final answer
    return response.text.replace("secret", "***")

agent = (
    builder.use_agent_middleware(timing)
    .use_model_middleware(model_log)
    .use_tool_middleware(guard)
    .use_response_middleware(redact)
    .build_agent()
)

wrapped = any_agent.as_builder().use_response_middleware(redact).build()   # any agent, custom ones too
```

Agent middleware may return a `StemResponse` (or text) without calling `next_`.

## Request hooks

```python
def rewrite(request):                 # provider request dict, before it is sent
    request["systemPrompt"] += "\nAlways cite files."
    return request

builder.configure_request(rewrite)
builder.on_request_prepared(lambda meta: print(meta.provider, meta.model, meta.tool_count))
```

## Bring your own model (chat client)

`use_chat_client` sends every model call to a Python function. It is the
Python side of the .NET `IChatClient` interop: route to any model library, a
gateway, or a scripted fake for tests.

```python
from stemcode import ChatResponse, ChatToolCall

def model(request):                          # ChatRequest: messages, tools, model_id
    last = request.messages[-1]
    if not any(m.tool_results for m in request.messages) and request.tools:
        return ChatResponse(tool_calls=[ChatToolCall("weather", {"city": "Lahore"})])
    return "It is 31 degrees."               # text, a ChatResponse, or a dict

agent = StemCodeClient.builder().use_chat_client(model, model_id="my-model").build_agent()
```

## Custom agents

Subclass `StemAgentBase` to write an agent in Python. It works everywhere a
built agent does: sessions, serialization, stores, middleware, workflows.

```python
from stemcode import StemAgentBase

class Counter(StemAgentBase):
    def create_session_state(self, session_id):
        return "0"                                 # saved with the session

    def run_core(self, request, session):         # session: CustomAgentSession
        session.state = str(int(session.state) + 1)
        session.emit("thinking... ")               # streams to on_assistant_text
        return f"Run {session.state}: {request.prompt}"

agent = Counter(name="counter")
```

## Workflows

Workflows connect steps into a graph. Steps run in rounds (supersteps); a
checkpoint is taken after each round.

```python
from stemcode import StemExecutor, StemWorkflowBuilder, StemWorkflowRunOptions

clean  = StemExecutor.create("clean", lambda text: text.strip())
count  = StemExecutor.create("count", lambda text: len(text))
review = StemExecutor.from_agent(reviewer_agent, "review")              # text in, text out
merge  = StemExecutor.join("merge", lambda items, ctx: {"length": items[0], "review": items[1]})

workflow = (
    StemWorkflowBuilder("review")
    .add_executor(clean)
    .add_parallel(count, review)        # both get clean's output
    .add_executor(merge)                # joins the parallel outputs
    .build()
)

result = workflow.run("  some diff  ", StemWorkflowRunOptions(on_event=print))
print(result.status, result.get_output())
```

Graphs can also be built with explicit edges, including loops and conditions:

```python
builder = (
    StemWorkflowBuilder("loop")
    .set_start(step)
    .add_edge(step, step, condition=lambda value: value < 5)
    .add_edge(step, done, condition=lambda value: value >= 5)
)
builder.add_fan_out(source, a, b)
builder.add_fan_in([a, b], merge)
```

A step function takes `(input)` or `(input, context)`. Values passed between
steps are JSON values. The `StemWorkflowContext` has `run_id`, `executor_id`,
`superstep`, and `shared_state` (a `dict[str, str]` shared by all steps and
saved with checkpoints).

**Human input and resuming.** `context.request_input(key, prompt)` returns the
answer for `key`, or suspends the run when there is none. Resume later, even in
another process:

```python
def approve(draft, context):
    answer = context.request_input("approval", f"Publish {draft}?")
    return draft if answer == "yes" else "rejected"

result = workflow.run("post", StemWorkflowRunOptions(checkpoint_store=store))
if result.is_suspended:
    print(result.pending_requests[0].prompt)
    saved = workflow.serialize_checkpoint(result.checkpoint)        # store anywhere

checkpoint = workflow.deserialize_checkpoint(saved)
done = workflow.resume(checkpoint, {"approval": "yes"})
# or: workflow.resume_from_store(result.run_id, result.checkpoint.checkpoint_id, store, {"approval": "yes"})
```

`InMemoryStemWorkflowCheckpointStore` keeps checkpoints in memory; subclass
`StemWorkflowCheckpointStore` (`save`, `load`, `list`) for durable storage.
`StemWorkflowRunOptions` also takes `max_supersteps` (default 100) and `run_id`.

A failing step raises `StemWorkflowError` with `executor_id` and `checkpoint`
(the last good checkpoint, so `resume` retries); the step's own exception is its
`__cause__`.

## Observability

```python
builder.with_logging(lambda entry: print(entry.level, entry.category, entry.message),
                     minimum_level="debug")
builder.with_open_telemetry_tracing(on_span=lambda span: print(span.name, span.duration_ms))
```

Spans come from the `StemCode.Sdk` activity source (`ACTIVITY_SOURCE_NAME`).
Without `on_span`, tracing is still enabled for any .NET OpenTelemetry listener
in the process.

## Discovery

```python
from stemcode import list_agent_profiles, list_models

for profile in list_agent_profiles(workspace_root="."):
    print(profile.name, profile.description)

for model in list_models("openai", api_key):
    print(model.id, model.context_window_tokens)
```

## Cancellation

```python
from stemcode import CancellationSource, StemCodeCanceledError

cancel = CancellationSource()
threading.Timer(10, cancel.cancel).start()
try:
    agent.run("Long task", session, cancel=cancel)
except StemCodeCanceledError:
    print("stopped")
```

Every long call (`run`, `run_turn`, `run_command`, `initialize`, workflow runs,
session operations) takes `cancel=`.

## Errors

All SDK errors derive from `StemCodeError` (`error_type`, `dotnet_type`,
`details`):

| Error | Raised when |
| --- | --- |
| `StemStructuredOutputError` | A typed answer never matched its schema |
| `StemWorkflowError` | A workflow step failed |
| `StemCodeInteractionRequiredError` | A run needed user input and no handler was set |
| `StemCodeCanceledError` | The run was canceled |

An exception raised in your own callback (tool, model, middleware, step) comes
back to the caller as the original Python exception.

## Threads

Clients, agents and workflows may be used from several threads; separate
sessions run in parallel.

## Runtime path

The package resolves the StemCode .NET SDK in this order:

1. `load_stemcode(runtime_path=...)`, `StemCodeClient.builder(runtime_path=...)`,
   or `STEMCODE_DOTNET_PATH`
2. a bundled `stemcode/_dotnet` payload, when the wheel was built with one
3. a NuGet package downloaded into the StemCode Python cache

The runtime path can be a folder containing `StemCode.dll` or the full path to
`StemCode.dll`. Publish output is preferred over a single assembly because
pythonnet must resolve StemCode's dependency assemblies too.

NuGet download settings:

- `STEMCODE_NUGET_PACKAGE`: package ID, default `StemCode`
- `STEMCODE_NUGET_VERSION`: package version, default matching `stemcode-sdk`
- `STEMCODE_NUGET_SOURCE`: flat-container source, default NuGet.org
- `STEMCODE_DOTNET_CACHE`: cache folder override

The NuGet package must contain `StemCode.dll` and its dependency DLLs in one of
these layouts: `tools/stemcode/<rid>/`, `tools/stemcode/any/`, `tools/<rid>/`,
`tools/`, `lib/net10.0/`.

To build a wheel with the .NET payload bundled instead of downloaded:

```powershell
$env:STEMCODE_BUNDLE_DOTNET = "1"
python -m build
```

To verify the NuGet download path end to end:

```powershell
python .\scripts\test_nuget_runtime.py --version 1.1.22
```

## Tests

The tests use a scripted `use_chat_client` model, so they need no network or
API key, only a published StemCode folder:

```powershell
dotnet publish ..\StemCode\StemCode.csproj -c Debug -f net10.0 -p:PublishDir=$PWD\.dotnet\
$env:STEMCODE_DOTNET_PATH = "$PWD\.dotnet"
pip install pytest
python -m pytest tests
```
