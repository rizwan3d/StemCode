"""The StemCode client, its builder, and the middleware contexts."""

from __future__ import annotations

import os
from collections import defaultdict
from dataclasses import dataclass, field
from typing import TYPE_CHECKING, Any, Callable, Mapping, Sequence

from ._host import host
from ._runtime import DotNetLoadError, load_stemcode
from .models import (
    AgentProfile,
    Attachment,
    LogEntry,
    McpServerConfiguration,
    OpenAiTransport,
    PermissionApprovalChoice,
    PreparedRequestMetadata,
    ReasoningEffort,
    Span,
    StemCodeCommandResult,
    StemCodeResult,
    StemCodeSession,
    StemRequest,
    StemResponse,
    ToolApprovalRequest,
    ToolCall,
    ToolExecutionBatchResult,
    ToolInvocationResult,
    _enum_value,
    _response_to_json,
)
from .tools import DynamicToolProvider, Tool, ToolResult, _call_flexible

if TYPE_CHECKING:
    from .agents import StemAgent, StemSession

__all__ = [
    "DotNetLoadError",
    "StemCodeClient",
    "StemCodeClientBuilder",
    "load_stemcode",
]

EVENT_NAMES = (
    "reasoning",
    "assistantMessageChunk",
    "toolCallsStarted",
    "toolResults",
    "executionPlanUpdated",
    "providerRetry",
    "statusMessage",
)


class CancellationSource:
    """Cancels a running SDK call. Pass it as ``cancel=`` and call :meth:`cancel` from another thread."""

    def __init__(self) -> None:
        self._handle: str = host.invoke("cancel.create")
        host.track(self, self._handle)

    def cancel(self) -> None:
        host.invoke("cancel.trigger", {"token": self._handle})


def _cancel_handle(cancel: CancellationSource | None) -> str | None:
    return cancel._handle if cancel is not None else None


# --- Events ----------------------------------------------------------------


class _EventHub:
    """Fans .NET events out to Python listeners."""

    def __init__(self) -> None:
        self._listeners: dict[str, list[Callable[[dict[str, Any]], Any]]] = defaultdict(list)
        self.callback_id = host.register(self._dispatch)

    def add(self, event: str, listener: Callable[[dict[str, Any]], Any]) -> None:
        if event not in EVENT_NAMES:
            raise ValueError(f"Unknown event '{event}'. Expected one of: {', '.join(EVENT_NAMES)}.")
        self._listeners[event].append(listener)

    def remove(self, event: str, listener: Callable[[dict[str, Any]], Any]) -> None:
        if listener in self._listeners.get(event, []):
            self._listeners[event].remove(listener)

    def _dispatch(self, kind: str, args: dict[str, Any]) -> None:
        for listener in list(self._listeners.get(kind, ())):
            listener(args)


class _EventSource:
    """Event subscription methods shared by clients and agents."""

    _events: _EventHub

    def on(self, event: str, listener: Callable[[dict[str, Any]], Any]) -> Any:
        """Subscribes to a raw event payload (a dict with camelCase keys).

        Events: ``reasoning``, ``assistantMessageChunk``, ``toolCallsStarted``,
        ``toolResults``, ``executionPlanUpdated``, ``providerRetry``,
        ``statusMessage``. Agent events also carry ``sessionId``.
        """

        self._events.add(event, listener)
        return self

    def off(self, event: str, listener: Callable[[dict[str, Any]], Any]) -> Any:
        self._events.remove(event, listener)
        return self

    def on_reasoning(self, callback: Callable[[str], Any]) -> Any:
        return self.on("reasoning", lambda e: callback(e.get("reasoningText", "")))

    def on_assistant_message_chunk(self, callback: Callable[..., Any], *callback_args: Any, **callback_kwargs: Any) -> Any:
        return self.on("assistantMessageChunk", lambda e: callback(e.get("text", ""), *callback_args, **callback_kwargs))

    def on_status(self, callback: Callable[[str, str], Any]) -> Any:
        return self.on("statusMessage", lambda e: callback(e.get("severity", ""), e.get("message", "")))

    def on_tool_calls_started(self, callback: Callable[[list[ToolCall]], Any]) -> Any:
        return self.on("toolCallsStarted", lambda e: callback([ToolCall._from_json(c) for c in e.get("toolCalls") or ()]))

    def on_tool_results(self, callback: Callable[[ToolExecutionBatchResult], Any]) -> Any:
        return self.on("toolResults", lambda e: callback(ToolExecutionBatchResult._from_json(e)))

    def on_execution_plan_updated(self, callback: Callable[[str], Any]) -> Any:
        return self.on("executionPlanUpdated", lambda e: callback(e.get("displayText", "")))

    def on_provider_retry(self, callback: Callable[[str], Any]) -> Any:
        return self.on("providerRetry", lambda e: callback(e.get("displayText", "")))


# --- Client ----------------------------------------------------------------


class StemCodeClient(_EventSource):
    """A single conversation with the StemCode agent. Synchronous; safe to use from worker threads."""

    def __init__(self, spec: dict[str, Any]) -> None:
        self._events = _EventHub()
        self._handle: str | None = host.invoke("client.create", {"spec": spec, "eventCallback": self._events.callback_id})

    @staticmethod
    def builder(runtime_path: str | os.PathLike[str] | None = None) -> "StemCodeClientBuilder":
        return StemCodeClientBuilder(runtime_path)

    create_builder = builder

    def __enter__(self) -> "StemCodeClient":
        return self

    def __exit__(self, exc_type: Any, exc: Any, traceback: Any) -> None:
        self.close()

    def initialize(self, cancel: CancellationSource | None = None) -> StemCodeSession:
        return StemCodeSession._from_json(
            host.invoke("client.initialize", {"client": self._require(), "cancel": _cancel_handle(cancel)})
        )

    def run_turn(
        self,
        prompt: str,
        attachments: Sequence[Attachment] = (),
        cancel: CancellationSource | None = None,
    ) -> StemCodeResult:
        result = host.invoke(
            "client.runTurn",
            {
                "client": self._require(),
                "prompt": prompt,
                "attachments": [attachment._to_json() for attachment in attachments],
                "cancel": _cancel_handle(cancel),
            },
        )
        return StemCodeResult._from_json(result)  # type: ignore[return-value]

    def run_command(self, command_text: str, cancel: CancellationSource | None = None) -> StemCodeCommandResult:
        return StemCodeCommandResult._from_json(
            host.invoke(
                "client.runCommand",
                {"client": self._require(), "commandText": command_text, "cancel": _cancel_handle(cancel)},
            )
        )

    def close(self) -> None:
        if self._handle is not None:
            handle, self._handle = self._handle, None
            host.invoke("client.dispose", {"client": handle})
            host.unregister(self._events.callback_id)

    dispose = close

    def _require(self) -> str:
        if self._handle is None:
            raise RuntimeError("The StemCode client was closed.")
        return self._handle


# --- Builder ---------------------------------------------------------------


class StemCodeClientBuilder:
    """Fluent builder mirroring ``StemCode.Sdk.StemCodeClientBuilder``.

    Calls are recorded and replayed in order on the .NET builder by
    :meth:`build` and :meth:`build_agent`, so the semantics match the .NET SDK.
    """

    def __init__(self, runtime_path: str | os.PathLike[str] | None = None) -> None:
        host.ensure_loaded(runtime_path)
        self._calls: list[dict[str, Any]] = []

    def _add(self, method: str, **args: Any) -> "StemCodeClientBuilder":
        self._calls.append({"m": method, "a": args})
        return self

    # Providers
    def use_anthropic(self, api_key: str, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseAnthropic", apiKey=api_key, model=model)

    def use_openai(
        self,
        api_key: str,
        model: str | None = None,
        transport: OpenAiTransport | str = OpenAiTransport.CHAT_COMPLETIONS,
    ) -> "StemCodeClientBuilder":
        return self._add("UseOpenAi", apiKey=api_key, model=model, transport=_enum_value(transport))

    def use_google_ai_studio(self, api_key: str, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseGoogleAiStudio", apiKey=api_key, model=model)

    def use_openrouter(self, api_key: str, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseOpenRouter", apiKey=api_key, model=model)

    def use_deepseek(self, api_key: str, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseDeepSeek", apiKey=api_key, model=model)

    def use_groq(self, api_key: str, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseGroq", apiKey=api_key, model=model)

    def use_cerebras(self, api_key: str, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseCerebras", apiKey=api_key, model=model)

    def use_ollama(self, base_url: str | None = None, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseOllama", baseUrl=base_url, model=model)

    def use_lm_studio(self, base_url: str | None = None, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseLmStudio", baseUrl=base_url, model=model)

    def use_openai_compatible(self, base_url: str, api_key: str, model: str | None = None) -> "StemCodeClientBuilder":
        return self._add("UseOpenAiCompatible", baseUrl=base_url, apiKey=api_key, model=model)

    def use_provider(
        self,
        provider_kind: str,
        base_url: str | None = None,
        api_key: str | None = None,
        model: str | None = None,
        openai_transport: OpenAiTransport | str = OpenAiTransport.CHAT_COMPLETIONS,
    ) -> "StemCodeClientBuilder":
        """Uses an explicit provider profile (``provider_kind`` such as ``openai``, ``anthropic``, ``ollamaCloud``)."""

        return self._add(
            "UseProvider",
            providerKind=provider_kind,
            baseUrl=base_url,
            apiKey=api_key,
            model=model,
            openAiTransport=_enum_value(openai_transport),
        )

    def use_chat_client(
        self,
        handler: Callable[["ChatRequest"], "ChatResponse | str | Mapping[str, Any]"],
        model_id: str | None = None,
    ) -> "StemCodeClientBuilder":
        """Sends every model call to ``handler`` instead of a built-in provider (the ``IChatClient`` interop)."""

        def invoke(kind: str, args: dict[str, Any]) -> Any:
            result = handler(ChatRequest._from_json(args))
            if isinstance(result, ChatResponse):
                return result._to_json()
            return result

        return self._add("UseChatClient", callback=host.register(invoke), modelId=model_id)

    # Agent configuration
    def with_model(self, model_id: str) -> "StemCodeClientBuilder":
        return self._add("WithModel", modelId=model_id)

    def with_workspace(self, workspace_path: str | os.PathLike[str]) -> "StemCodeClientBuilder":
        return self._add("WithWorkspace", path=os.fspath(workspace_path))

    def with_profile(self, profile_name: str) -> "StemCodeClientBuilder":
        return self._add("WithProfile", name=profile_name)

    def use_profile(self, profile: AgentProfile) -> "StemCodeClientBuilder":
        return self._add("UseProfile", profile=profile._to_json())

    def without_profile(self) -> "StemCodeClientBuilder":
        return self._add("WithoutProfile")

    def without_tools(self) -> "StemCodeClientBuilder":
        return self._add("WithoutTools")

    def use_build_tool(self) -> "StemCodeClientBuilder":
        return self._add("UseBuildTool")

    def with_thinking_mode(self, thinking_mode: str) -> "StemCodeClientBuilder":
        return self._add("WithThinkingMode", mode=thinking_mode)

    def with_thinking_enabled(self, enabled: bool) -> "StemCodeClientBuilder":
        return self._add("WithThinkingEnabled", enabled=bool(enabled))

    def with_reasoning_effort(self, reasoning_effort: ReasoningEffort | str) -> "StemCodeClientBuilder":
        return self._add("WithReasoningEffort", effort=_enum_value(reasoning_effort))

    def with_system_prompt(self, system_prompt: str) -> "StemCodeClientBuilder":
        return self._add("WithSystemPrompt", prompt=system_prompt)

    def with_exact_system_prompt(self, system_prompt: str) -> "StemCodeClientBuilder":
        return self._add("WithExactSystemPrompt", prompt=system_prompt)

    def use_stemcode_system_prompt(self) -> "StemCodeClientBuilder":
        return self._add("UseStemCodeSystemPrompt")

    def without_system_prompt(self) -> "StemCodeClientBuilder":
        return self._add("WithoutSystemPrompt")

    def auto_approve_tools(self) -> "StemCodeClientBuilder":
        return self._add("AutoApproveTools")

    # Session and persistence
    def resume_session(self, section_id: str) -> "StemCodeClientBuilder":
        return self._add("ResumeSession", sectionId=section_id)

    def use_in_memory_storage(self) -> "StemCodeClientBuilder":
        return self._add("UseInMemoryStorage")

    def disable_conversation_persistence(self) -> "StemCodeClientBuilder":
        return self._add("DisableConversationPersistence")

    def disable_event_logging(self) -> "StemCodeClientBuilder":
        return self._add("DisableEventLogging")

    # Extensibility
    def configure_request(self, transform: Callable[[dict[str, Any]], dict[str, Any] | None]) -> "StemCodeClientBuilder":
        """Rewrites the final provider request. ``transform`` gets a dict and returns the changed dict (or ``None``)."""

        def invoke(kind: str, args: dict[str, Any]) -> Any:
            request = args.get("request") or {}
            result = transform(request)
            return request if result is None else result

        return self._add("ConfigureRequest", callback=host.register(invoke))

    def on_request_prepared(self, callback: Callable[[PreparedRequestMetadata], Any]) -> "StemCodeClientBuilder":
        def invoke(kind: str, args: dict[str, Any]) -> None:
            callback(
                PreparedRequestMetadata(
                    provider=args.get("provider", ""),
                    endpoint=args.get("endpoint"),
                    model=args.get("model", ""),
                    tool_count=int(args.get("toolCount") or 0),
                    reasoning_effort=args.get("reasoningEffort"),
                    thinking_mode=args.get("thinkingMode"),
                    open_ai_transport=args.get("openAiTransport", ""),
                )
            )

        return self._add("OnRequestPrepared", callback=host.register(invoke))

    def add_tool(self, tool: Tool) -> "StemCodeClientBuilder":
        return self._add("AddTool", tool=tool._to_spec())

    def add_tool_provider(self, provider: DynamicToolProvider) -> "StemCodeClientBuilder":
        return self._add("AddToolProvider", provider=provider._ensure_handle())

    def add_mcp_server(self, server: McpServerConfiguration | Mapping[str, Any]) -> "StemCodeClientBuilder":
        config = server._to_json() if isinstance(server, McpServerConfiguration) else dict(server)
        return self._add("AddMcpServer", server=config)

    def use_interaction_handler(self, handler: "InteractionHandler") -> "StemCodeClientBuilder":
        def invoke(kind: str, args: dict[str, Any]) -> Any:
            if args.get("type") == "selection":
                return handler.provide_selection(SelectionPrompt._from_json(args))
            return handler.provide_text(TextPrompt._from_json(args))

        return self._add("UseInteractionHandler", callback=host.register(invoke))

    def use_tool_approval(
        self,
        handler: Callable[[ToolApprovalRequest], PermissionApprovalChoice | str | bool],
    ) -> "StemCodeClientBuilder":
        def invoke(kind: str, args: dict[str, Any]) -> Any:
            choice = handler(
                ToolApprovalRequest(
                    agent_name=args.get("agentName", ""),
                    tool_name=args.get("toolName", ""),
                    tool_kind=args.get("toolKind", ""),
                    tool_tags=tuple(args.get("toolTags") or ()),
                    subjects=tuple(args.get("subjects") or ()),
                    reason=args.get("reason", ""),
                )
            )
            return choice if isinstance(choice, bool) else _enum_value(choice)

        return self._add("UseToolApproval", callback=host.register(invoke))

    # Middleware
    def use_agent_middleware(self, middleware: "AgentMiddleware") -> "StemCodeClientBuilder":
        return self._add("UseAgentMiddleware", callback=_agent_middleware_callback(middleware))

    def use_model_middleware(self, middleware: "ModelMiddleware") -> "StemCodeClientBuilder":
        return self._add("UseModelMiddleware", callback=_model_middleware_callback(middleware))

    def use_tool_middleware(self, middleware: "ToolMiddleware") -> "StemCodeClientBuilder":
        return self._add("UseToolMiddleware", callback=_tool_middleware_callback(middleware))

    def use_response_middleware(self, middleware: "ResponseMiddleware") -> "StemCodeClientBuilder":
        return self._add("UseResponseMiddleware", callback=_response_middleware_callback(middleware))

    # Observability
    def with_logging(
        self,
        callback: Callable[[LogEntry], Any],
        minimum_level: str = "information",
    ) -> "StemCodeClientBuilder":
        """Forwards SDK log entries at ``minimum_level`` or above (trace, debug, information, warning, error, critical)."""

        def invoke(kind: str, args: dict[str, Any]) -> None:
            callback(
                LogEntry(
                    level=args.get("level", ""),
                    category=args.get("category", ""),
                    message=args.get("message", ""),
                    event_id=int(args.get("eventId") or 0),
                    exception=args.get("exception"),
                )
            )

        return self._add("WithLogging", callback=host.register(invoke), minimumLevel=minimum_level)

    def with_open_telemetry_tracing(self, on_span: Callable[[Span], Any] | None = None) -> "StemCodeClientBuilder":
        """Emits spans on the ``StemCode.Sdk`` activity source; ``on_span`` receives each finished span."""

        callback = None
        if on_span is not None:

            def invoke(kind: str, args: dict[str, Any]) -> None:
                on_span(
                    Span(
                        name=args.get("name", ""),
                        operation_name=args.get("operationName", ""),
                        trace_id=args.get("traceId", ""),
                        span_id=args.get("spanId", ""),
                        parent_span_id=args.get("parentSpanId"),
                        start_time_utc=args.get("startTimeUtc", ""),
                        duration_ms=float(args.get("durationMs") or 0),
                        status=args.get("status", ""),
                        status_description=args.get("statusDescription"),
                        tags=dict(args.get("tags") or {}),
                    )
                )

            callback = host.register(invoke)
        return self._add("WithOpenTelemetryTracing", callback=callback)

    def enable_product_telemetry(self) -> "StemCodeClientBuilder":
        return self._add("EnableProductTelemetry")

    def with_app_surface(self, app_surface: str) -> "StemCodeClientBuilder":
        return self._add("WithAppSurface", appSurface=app_surface)

    # Construction
    def _spec(self) -> dict[str, Any]:
        return {"calls": list(self._calls)}

    def build(self) -> StemCodeClient:
        return StemCodeClient(self._spec())

    def build_agent(self, name: str | None = None, id: str | None = None, description: str | None = None) -> "StemAgent":
        from .agents import StemAgent

        return StemAgent._build(self._spec(), name, id, description)


# --- Chat client interop -------------------------------------------------------


@dataclass(frozen=True)
class ChatMessage:
    role: str
    text: str
    reasoning: str | None = None
    tool_calls: tuple[dict[str, Any], ...] = ()
    """``{"id", "name", "arguments"}`` calls the assistant made."""
    tool_results: tuple[dict[str, Any], ...] = ()
    """``{"callId", "result"}`` results sent back to the model."""
    attachments: tuple[dict[str, Any], ...] = ()


@dataclass(frozen=True)
class ChatRequest:
    """One model call routed to a ``use_chat_client`` handler."""

    model_id: str | None
    messages: tuple[ChatMessage, ...]
    tools: tuple[dict[str, Any], ...]
    reasoning_effort: str | None = None

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "ChatRequest":
        return cls(
            model_id=data.get("modelId"),
            messages=tuple(
                ChatMessage(
                    role=item.get("role", ""),
                    text=item.get("text") or "",
                    reasoning=item.get("reasoning"),
                    tool_calls=tuple(item.get("toolCalls") or ()),
                    tool_results=tuple(item.get("toolResults") or ()),
                    attachments=tuple(item.get("attachments") or ()),
                )
                for item in data.get("messages") or ()
            ),
            tools=tuple(data.get("tools") or ()),
            reasoning_effort=data.get("reasoningEffort"),
        )


@dataclass
class ChatToolCall:
    name: str
    arguments: Mapping[str, Any] = field(default_factory=dict)
    id: str | None = None


@dataclass
class ChatResponse:
    """A model answer from a ``use_chat_client`` handler: text and/or tool calls."""

    text: str | None = None
    tool_calls: Sequence[ChatToolCall] = ()
    reasoning: str | None = None
    input_tokens: int | None = None
    output_tokens: int | None = None

    def _to_json(self) -> dict[str, Any]:
        usage = None
        if self.input_tokens is not None or self.output_tokens is not None:
            usage = {"inputTokens": self.input_tokens, "outputTokens": self.output_tokens}
        return {
            "text": self.text,
            "reasoning": self.reasoning,
            "toolCalls": [{"id": call.id, "name": call.name, "arguments": dict(call.arguments)} for call in self.tool_calls],
            "usage": usage,
        }


# --- Interaction handler -----------------------------------------------------


@dataclass(frozen=True)
class SelectionPrompt:
    title: str
    description: str | None
    options: tuple[dict[str, Any], ...]
    """``{"label", "description", "section", "value"}`` per option."""
    default_index: int = 0
    allow_cancellation: bool = True

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "SelectionPrompt":
        return cls(
            title=data.get("title", ""),
            description=data.get("description"),
            options=tuple(data.get("options") or ()),
            default_index=int(data.get("defaultIndex") or 0),
            allow_cancellation=bool(data.get("allowCancellation", True)),
        )


@dataclass(frozen=True)
class TextPrompt:
    label: str
    description: str | None = None
    default_value: str | None = None
    allow_cancellation: bool = True
    is_secret: bool = False

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "TextPrompt":
        return cls(
            label=data.get("label", ""),
            description=data.get("description"),
            default_value=data.get("defaultValue"),
            allow_cancellation=bool(data.get("allowCancellation", True)),
            is_secret=bool(data.get("isSecret")),
        )


class InteractionHandler:
    """Answers interactive prompts. Return an option index (``-1`` cancels) or text (``None`` cancels)."""

    def provide_selection(self, prompt: SelectionPrompt) -> int:
        return prompt.default_index

    def provide_text(self, prompt: TextPrompt) -> str | None:
        return prompt.default_value


# --- Middleware ----------------------------------------------------------------


@dataclass(frozen=True)
class AgentInfo:
    id: str
    name: str
    description: str | None = None


@dataclass
class AgentRunContext:
    """One agent run as it flows through agent and response middleware."""

    agent: AgentInfo
    request: StemRequest
    session: "StemSession | None"
    items: dict[str, Any]
    _next: Callable[["AgentRunContext"], StemResponse] | None = field(default=None, repr=False)


@dataclass
class ModelCallContext:
    """One model call. ``request`` is the provider request as a dict (``modelId``, ``systemPrompt``,
    ``messages``, ``tools``, ...); change it in place before calling ``next``."""

    request: dict[str, Any]


@dataclass
class ToolCallContext:
    """One tool call as it flows through tool middleware."""

    tool_call: ToolCall
    session_id: str
    execution_phase: str
    allowed_tool_names: tuple[str, ...]

    def deny(self, reason: str) -> "ToolDenial":
        """Returns a permission-denied result to use instead of running the tool."""

        return ToolDenial(reason)


@dataclass(frozen=True)
class ToolDenial:
    reason: str


AgentNext = Callable[..., StemResponse]
AgentMiddleware = Callable[[AgentRunContext, AgentNext], "StemResponse | str"]
ModelNext = Callable[..., dict[str, Any]]
ModelMiddleware = Callable[[ModelCallContext, ModelNext], "dict[str, Any] | str"]
ToolNext = Callable[..., ToolInvocationResult]
ToolMiddleware = Callable[[ToolCallContext, ToolNext], "ToolInvocationResult | ToolResult | ToolDenial"]
ResponseMiddleware = Callable[[AgentRunContext, StemResponse], "StemResponse | str"]


def _run_context(args: dict[str, Any]) -> AgentRunContext:
    from .agents import StemSession

    agent = args.get("agent") or {}
    session = args.get("session")
    return AgentRunContext(
        agent=AgentInfo(agent.get("id", ""), agent.get("name", ""), agent.get("description")),
        request=StemRequest._from_json(args.get("request") or {}),
        session=StemSession._from_json(session, owned=False) if session else None,
        items=dict(args.get("items") or {}),
    )


def _agent_middleware_callback(middleware: AgentMiddleware) -> str:
    def invoke(kind: str, args: dict[str, Any]) -> Any:
        context = _run_context(args)
        token = args.get("next")

        def next_(ctx: AgentRunContext | None = None) -> StemResponse:
            current = ctx or context
            result = host.invoke(
                "next",
                {
                    "token": token,
                    "args": {
                        "request": current.request._to_json(),
                        "session": current.session.handle if current.session else None,
                        "items": current.items,
                    },
                },
            )
            return StemResponse._from_json(result)

        response = middleware(context, next_)
        return {"response": _response_to_json(response), "items": context.items}

    return host.register(invoke)


def _response_middleware_callback(middleware: ResponseMiddleware) -> str:
    def invoke(kind: str, args: dict[str, Any]) -> Any:
        context = _run_context(args)
        response = StemResponse._from_json(args.get("response") or {})
        return _response_to_json(middleware(context, response))

    return host.register(invoke)


def _model_middleware_callback(middleware: ModelMiddleware) -> str:
    def invoke(kind: str, args: dict[str, Any]) -> Any:
        context = ModelCallContext(dict(args.get("request") or {}))
        token = args.get("next")

        def next_(ctx: ModelCallContext | None = None) -> dict[str, Any]:
            current = ctx or context
            return host.invoke("next", {"token": token, "args": {"request": current.request}})

        return middleware(context, next_)

    return host.register(invoke)


def _tool_middleware_callback(middleware: ToolMiddleware) -> str:
    def invoke(kind: str, args: dict[str, Any]) -> Any:
        context = ToolCallContext(
            tool_call=ToolCall._from_json(args.get("toolCall") or {}),
            session_id=args.get("sessionId", ""),
            execution_phase=args.get("executionPhase", ""),
            allowed_tool_names=tuple(args.get("allowedToolNames") or ()),
        )
        token = args.get("next")

        def next_(ctx: ToolCallContext | None = None) -> ToolInvocationResult:
            current = ctx or context
            result = host.invoke("next", {"token": token, "args": {"toolCall": current.tool_call._to_json()}})
            return ToolInvocationResult._from_json(result)

        result = middleware(context, next_)
        if isinstance(result, ToolDenial):
            return {"deny": result.reason}
        if isinstance(result, ToolResult):
            return {
                "toolCallId": context.tool_call.id,
                "toolName": context.tool_call.name,
                **result._to_json(),
            }
        if isinstance(result, ToolInvocationResult):
            return result._to_json()
        return result

    return host.register(invoke)


# Keep ``_call_flexible`` importable from here for the other modules.
_call = _call_flexible
