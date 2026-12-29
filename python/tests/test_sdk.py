"""End-to-end tests for the Python SDK against a real StemCode.dll.

Model calls go to a scripted ``use_chat_client`` handler, so no network or
API key is needed. Point ``STEMCODE_DOTNET_PATH`` at a published StemCode
folder (``dotnet publish StemCode/StemCode.csproj -c Debug -f net10.0``).
"""

from __future__ import annotations

import json
import os
import tempfile
import threading
from dataclasses import dataclass

import pytest

if not os.getenv("STEMCODE_DOTNET_PATH"):
    pytest.skip("STEMCODE_DOTNET_PATH is not set", allow_module_level=True)

from stemcode import (  # noqa: E402
    AgentProfile,
    ChatResponse,
    ChatToolCall,
    FileStemSessionStore,
    InMemoryStemSessionStore,
    InMemoryStemWorkflowCheckpointStore,
    PermissionApprovalChoice,
    ReasoningEffort,
    StemAgentBase,
    StemCodeBuildTools,
    StemCodeClient,
    StemExecutor,
    StemRequest,
    StemResponse,
    StemRunOptions,
    StemSessionStore,
    StemWorkflowBuilder,
    StemWorkflowError,
    StemWorkflowRunOptions,
    Tool,
    ToolResult,
    list_agent_profiles,
)

WORKSPACE = tempfile.mkdtemp(prefix="stemcode-py-")


def last_user_text(request) -> str:
    users = [message for message in request.messages if message.role == "user"]
    return users[-1].text if users else ""


def echo_model(request):
    return "echo:" + last_user_text(request)


def builder(model=echo_model):
    return (
        StemCodeClient.builder()
        .use_chat_client(model, model_id="fake-model")
        .use_in_memory_storage()
        .with_workspace(WORKSPACE)
    )


# --- Client ------------------------------------------------------------------


def test_client_runs_turns_and_streams_events():
    chunks: list[str] = []
    with builder().build() as client:
        client.on_assistant_message_chunk(chunks.append)
        session = client.initialize()
        assert session.model_id == "fake-model"

        result = client.run_turn("hello")
        assert result.response_text == "echo:hello"
        assert "".join(chunks) == "echo:hello"


def test_request_hooks_and_observability_callbacks():
    prepared = []
    logs = []
    seen_requests = []

    def configure(request):
        seen_requests.append(request["systemPrompt"])
        request["systemPrompt"] = "rewritten"
        return request

    def model(request):
        system = [message.text for message in request.messages if message.role == "system"]
        return "system=" + (system[0] if system else "")

    with (
        builder(model)
        .with_system_prompt("original")
        .configure_request(configure)
        .on_request_prepared(prepared.append)
        .with_logging(logs.append, minimum_level="trace")
        .with_open_telemetry_tracing(on_span=lambda span: None)
        .with_reasoning_effort(ReasoningEffort.LOW)
        .build()
    ) as client:
        client.initialize()
        assert client.run_turn("hi").response_text == "system=rewritten"

    assert seen_requests and seen_requests[0] == "original"
    assert prepared and prepared[0].model == "fake-model"


# --- Agents and sessions -------------------------------------------------------


def test_agent_sessions_serialize_clone_and_stores():
    agent = builder().build_agent(name="echo")
    session = agent.create_session()
    assert agent.run("one", session).text == "echo:one"
    assert agent.run("two", session).text == "echo:two"
    assert session.turn_count == 2

    session.set_metadata("owner", "tests")
    restored = agent.deserialize_session(agent.serialize_session(session))
    assert restored.id == session.id
    assert restored.metadata["owner"] == "tests"
    assert restored.turn_count == 2

    copy = agent.clone_session(restored)
    assert copy.id != restored.id

    for store in (InMemoryStemSessionStore(), FileStemSessionStore(tempfile.mkdtemp()), DictStore()):
        agent.save_session(session, store)
        assert session.id in store.list()
        loaded = agent.load_session(session.id, store)
        assert loaded is not None and loaded.turn_count == 2
        assert agent.load_session("missing", store) is None


class DictStore(StemSessionStore):
    def __init__(self):
        self.data: dict[str, str] = {}

    def save(self, session_id, serialized_session):
        self.data[session_id] = serialized_session

    def load(self, session_id):
        return self.data.get(session_id)

    def delete(self, session_id):
        return self.data.pop(session_id, None) is not None

    def list(self):
        return sorted(self.data)


def test_run_options_and_streaming():
    seen = []

    def model(request):
        seen.append(request)
        return "streamed answer"

    agent = builder(model).build_agent()
    chunks: list[str] = []
    response = agent.run(
        StemRequest(
            "hi",
            options=StemRunOptions(model_id="fake-model", on_assistant_text=chunks.append, additional_instructions="be brief"),
        )
    )
    assert response.text == "streamed answer"
    assert "".join(chunks) == "streamed answer"
    assert seen[-1].model_id == "fake-model"
    assert "be brief" in last_user_text(seen[-1])


@dataclass
class BugReport:
    title: str
    severity: str
    files: list[str]


def test_typed_output():
    def model(request):
        return 'Here you go:\n```json\n{"title": "Crash", "severity": "high", "files": ["a.py"]}\n```'

    agent = builder(model).build_agent()
    typed = agent.run_typed("Describe the bug", BugReport)
    assert typed.value == BugReport("Crash", "high", ["a.py"])


# --- Middleware, tools and approval ---------------------------------------------


def test_agent_model_and_response_middleware():
    order = []

    def agent_mw(context, next_):
        order.append("agent")
        context.request.prompt = context.request.prompt + "!"
        context.items["seen"] = True
        return next_(context)

    def model_mw(context, next_):
        order.append("model")
        if "cached" in json.dumps(context.request["messages"]):
            return {"text": "from cache"}
        return next_(context)

    def response_mw(context, response):
        order.append("response")
        response.text = response.text.upper()
        return response

    agent = (
        builder()
        .use_agent_middleware(agent_mw)
        .use_model_middleware(model_mw)
        .use_response_middleware(response_mw)
        .build_agent()
    )
    assert agent.run("hello").text == "ECHO:HELLO!"
    assert agent.run("cached").text == "FROM CACHE"
    assert order[:3] == ["agent", "model", "response"]


def tool_calling_model(tool_name):
    def model(request):
        results = [result for message in request.messages for result in message.tool_results]
        if results:
            return "tool said " + str(results[-1]["result"])
        return ChatResponse(tool_calls=[ChatToolCall(tool_name, {"city": "Lahore"}, id="call-1")])

    return model


def test_custom_tool_with_approval_and_tool_middleware():
    calls = []
    approvals = []

    weather = Tool(
        name="weather",
        description="Weather for a city.",
        handler=lambda args, context: calls.append((args, context.tool_call_id)) or {"city": args["city"], "temp": 31},
        schema={"type": "object", "properties": {"city": {"type": "string"}}},
        approval_mode="requireApproval",
    )

    def approve(request):
        approvals.append(request.tool_name)
        return PermissionApprovalChoice.ALLOW_ONCE

    audited = []

    def tool_mw(context, next_):
        audited.append(context.tool_call.name)
        return next_(context)

    agent = (
        builder(tool_calling_model("weather"))
        .use_profile(AgentProfile(name="weather", enabled_tools=["weather"]))
        .add_tool(weather)
        .use_tool_approval(approve)
        .use_tool_middleware(tool_mw)
        .build_agent()
    )
    response = agent.run("weather please")
    assert calls and calls[0][0] == {"city": "Lahore"}
    assert approvals == ["weather"]
    assert audited == ["weather"]
    assert "31" in response.text


def test_tool_middleware_can_deny():
    ran = []
    probe = Tool("probe", "Probe.", lambda args: ran.append(1) or ToolResult.success("ran"))
    agent = (
        builder(tool_calling_model("probe"))
        .use_profile(AgentProfile(name="probe", enabled_tools=["probe"]))
        .add_tool(probe)
        .auto_approve_tools()
        .use_tool_middleware(lambda context, next_: context.deny("not here"))
        .build_agent()
    )
    response = agent.run("try it")
    assert ran == []
    assert "not here" in response.text


def test_callback_errors_keep_their_type():
    class Boom(RuntimeError):
        pass

    def model(request):
        raise Boom("model exploded")

    agent = builder(model).build_agent()
    with pytest.raises(Boom, match="model exploded"):
        agent.run("hi")


# --- Custom agents ---------------------------------------------------------------


class CounterAgent(StemAgentBase):
    def create_session_state(self, session_id):
        return "0"

    def run_core(self, request, session):
        count = int(session.state or "0") + 1
        session.state = str(count)
        session.emit(f"#{count} ")
        return StemResponse(f"{request.prompt} #{count}")


def test_custom_agent_state_serialization_and_middleware():
    agent = CounterAgent(name="counter")
    session = agent.create_session()
    assert agent.run("a", session).text == "a #1"
    assert agent.run("b", session).text == "b #2"
    assert session.state == "2"

    copy = agent.clone_session(session)
    assert agent.run("c", copy).text == "c #3"
    assert agent.run("d", session).text == "d #3"

    chunks: list[str] = []
    agent.run("e", session, options=StemRunOptions(on_assistant_text=chunks.append))
    assert chunks == ["#4 "]

    wrapped = agent.as_builder().use_response_middleware(lambda context, response: response.text + "?").build()
    assert wrapped.run("f").text == "f #1?"


# --- Workflows -------------------------------------------------------------------


def test_workflow_parallel_join_and_agents():
    shout = builder(lambda request: last_user_text(request).upper()).build_agent(name="shout")

    clean = StemExecutor.create("clean", lambda text: text.strip())
    count = StemExecutor.create("count", lambda text: len(text))
    agent_step = StemExecutor.from_agent(shout, "shout")
    merge = StemExecutor.join("merge", lambda items, context: {"length": items[0], "loud": items[1]})

    workflow = StemWorkflowBuilder("review").add_executor(clean).add_parallel(count, agent_step).add_executor(merge).build()

    events = []
    result = workflow.run("  diff text  ", StemWorkflowRunOptions(on_event=events.append))
    assert result.status == "completed"
    assert result.get_output() == {"length": 9, "loud": "DIFF TEXT"}
    assert any(event.kind == "executorCompleted" for event in events)


def test_workflow_loops_with_conditions_and_shared_state():
    def bump(value, context):
        context.shared_state["visits"] = str(int(context.shared_state.get("visits", "0")) + 1)
        return value + 1

    step = StemExecutor.create("bump", bump)
    done = StemExecutor.create("done", lambda value: f"reached {value}")
    workflow = (
        StemWorkflowBuilder("loop")
        .set_start(step)
        .add_edge(step, step, condition=lambda value: value < 5)
        .add_edge(step, done, condition=lambda value: value >= 5)
        .build()
    )
    assert workflow.run(0).get_output() == "reached 5"


def test_workflow_suspends_and_resumes_from_serialized_checkpoint():
    def approve(draft, context):
        answer = context.request_input("approval", f"Publish {draft}?")
        return draft if answer == "yes" else "rejected"

    def build():
        return StemWorkflowBuilder("approval").add_executor(StemExecutor.create("approve", approve)).build()

    store = InMemoryStemWorkflowCheckpointStore()
    run = build().run("post", StemWorkflowRunOptions(checkpoint_store=store))
    assert run.is_suspended
    assert run.pending_requests[0].key == "approval"
    assert store.list(run.run_id)

    serialized = build().serialize_checkpoint(run.checkpoint)
    fresh = build()
    resumed = fresh.resume(fresh.deserialize_checkpoint(serialized), {"approval": "yes"})
    assert resumed.status == "completed"
    assert resumed.get_output() == "post"

    from_store = build().resume_from_store(run.run_id, run.checkpoint.checkpoint_id, store, {"approval": "no"})
    assert from_store.get_output() == "rejected"


def test_workflow_step_failure_raises_workflow_error():
    def fail(value):
        raise ValueError("bad step")

    workflow = StemWorkflowBuilder("fails").add_executor(StemExecutor.create("fail", fail)).build()
    with pytest.raises(StemWorkflowError) as error:
        workflow.run("x")
    assert error.value.executor_id == "fail"
    assert isinstance(error.value.__cause__, ValueError)
    assert error.value.checkpoint is not None


def test_workflow_edge_types_are_checked_when_added():
    merge = StemExecutor.join("merge", lambda items: items)
    start = StemExecutor.create("start", lambda value: value)
    with pytest.raises(Exception, match="accepts"):
        StemWorkflowBuilder("bad").add_edge(start, merge)


# --- Discovery and concurrency ----------------------------------------------------


def test_discovery():
    assert any(profile.name == StemCodeBuildTools.PROFILE_NAME for profile in list_agent_profiles())
    assert StemCodeBuildTools.FILE_READ in StemCodeBuildTools.all()


def test_sessions_run_concurrently_from_threads():
    agent = builder().build_agent()
    results: dict[int, str] = {}

    def work(index):
        results[index] = agent.run(f"t{index}").text

    threads = [threading.Thread(target=work, args=(index,)) for index in range(4)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join(timeout=120)
    assert results == {index: f"echo:t{index}" for index in range(4)}


def test_dynamic_tool_provider_and_run_command():
    from stemcode import DynamicToolProvider

    hits = []
    provider = DynamicToolProvider([Tool("dyn_probe", "Dynamic probe.", lambda args: hits.append(1) or "dynamic ok")])
    agent = (
        builder(tool_calling_model("dyn_probe"))
        .use_profile(AgentProfile(name="dyn", enabled_tools=["dyn_probe"]))
        .add_tool_provider(provider)
        .auto_approve_tools()
        .build_agent()
    )
    assert "dynamic ok" in agent.run("go").text
    assert hits == [1]

    with builder().build() as client:
        client.initialize()
        result = client.run_command("/help")
        assert result.session.model_id == "fake-model"


def test_cancellation():
    from stemcode import CancellationSource, StemCodeCanceledError

    release = threading.Event()

    def slow_model(request):
        release.wait(10)
        return "late"

    cancel = CancellationSource()
    agent = builder(slow_model).build_agent()

    def trigger():
        cancel.cancel()
        release.set()

    threading.Timer(0.5, trigger).start()
    with pytest.raises(StemCodeCanceledError):
        agent.run("slow", cancel=cancel)


def test_logging_receives_entries():
    logs = []
    with builder().with_logging(logs.append, minimum_level="trace").build() as client:
        client.initialize()
        client.run_turn("hi")
    assert logs, "expected at least one log entry"


def test_interaction_handler_answers_ask_question():
    from stemcode import InteractionHandler

    prompts = []

    class Answers(InteractionHandler):
        def provide_selection(self, prompt):
            prompts.append(("selection", prompt.title))
            return 1

        def provide_text(self, prompt):
            prompts.append(("text", prompt.label))
            return "typed answer"

    def model(request):
        results = [result for message in request.messages for result in message.tool_results]
        if results:
            return "answer: " + str(results[-1]["result"])
        return ChatResponse(
            tool_calls=[
                ChatToolCall(
                    StemCodeBuildTools.ASK_QUESTION,
                    {"question": "Pick a color", "options": [{"label": "red"}, {"label": "blue"}], "allowFreeText": False},
                    id="ask-1",
                )
            ]
        )

    agent = (
        builder(model)
        .use_profile(AgentProfile(name="ask", enabled_tools=[StemCodeBuildTools.ASK_QUESTION]))
        .use_interaction_handler(Answers())
        .auto_approve_tools()
        .build_agent()
    )
    response = agent.run("ask me")
    assert prompts and prompts[0][0] == "selection"
    assert "blue" in response.text
