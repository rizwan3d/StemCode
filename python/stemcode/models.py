"""Data types shared by the StemCode Python SDK."""

from __future__ import annotations

import base64
import dataclasses
import json
import mimetypes
from dataclasses import dataclass, field
from enum import Enum
from pathlib import Path
from typing import Any, Callable, Mapping, Sequence

ACTIVITY_SOURCE_NAME = "StemCode.Sdk"
"""Name of the .NET ``ActivitySource`` that SDK spans are emitted on."""


class ReasoningEffort(str, Enum):
    NONE = "none"
    MINIMAL = "minimal"
    LOW = "low"
    MEDIUM = "medium"
    HIGH = "high"
    XHIGH = "xhigh"
    MAX = "max"


class PermissionApprovalChoice(str, Enum):
    """Answer to a tool approval request. The ``*_FOR_AGENT`` choices are remembered for the session."""

    ALLOW_ONCE = "allowOnce"
    ALLOW_FOR_AGENT = "allowForAgent"
    DENY_ONCE = "denyOnce"
    DENY_FOR_AGENT = "denyForAgent"


class OpenAiTransport(str, Enum):
    CHAT_COMPLETIONS = "chatCompletions"
    RESPONSES = "responses"
    AUTO = "auto"


class ToolResultStatus(str, Enum):
    SUCCESS = "success"
    INVALID_ARGUMENTS = "invalidArguments"
    NOT_FOUND = "notFound"
    EXECUTION_ERROR = "executionError"
    PERMISSION_DENIED = "permissionDenied"


class StemCodeBuildTools:
    """Names of the tools in the ``build`` profile selected by ``use_build_tool()``."""

    PROFILE_NAME = "build"
    AGENT_DELEGATE = "agent_delegate"
    AGENT_ORCHESTRATE = "agent_orchestrate"
    APPLY_PATCH = "apply_patch"
    ASK_QUESTION = "ask_question"
    CODEBASE_INDEX = "codebase_index"
    CODE_INTELLIGENCE = "code_intelligence"
    DIRECTORY_LIST = "directory_list"
    FILE_DELETE = "file_delete"
    FILE_READ = "file_read"
    INSERT_CONTENT = "insert_content"
    FILE_WRITE = "file_write"
    HEADLESS_BROWSER = "headless_browser"
    PLANNING_MODE = "planning_mode"
    REPO_MEMORY = "repo_memory"
    SEARCH_FILES = "search_files"
    SEARCH_AND_REPLACE = "search_and_replace"
    SHELL_COMMAND = "shell_command"
    SKILL_LOAD = "skill_load"
    TEXT_SEARCH = "text_search"
    UPDATE_PLAN = "update_plan"
    WEB_SEARCH = "web_search"

    @classmethod
    def all(cls) -> tuple[str, ...]:
        """Every build tool name, as reported by the loaded runtime."""

        from ._host import host

        host.ensure_loaded()
        return tuple(host.info.get("buildTools") or ())


def _enum_value(value: Any) -> Any:
    return value.value if isinstance(value, Enum) else value


# --- Client results ------------------------------------------------------


@dataclass(frozen=True)
class ConversationMessage:
    role: str
    content: str | None
    reasoning_content: str | None = None
    reasoning_details_json: str | None = None


@dataclass(frozen=True)
class StemCodeSession:
    """Details of an initialized client session."""

    session_id: str
    provider_name: str
    model_id: str
    agent_profile_name: str
    thinking_mode: str
    reasoning_effort: str | None
    show_thinking: bool
    section_title: str
    is_resumed_section: bool
    available_model_ids: tuple[str, ...]
    conversation_history: tuple[ConversationMessage, ...] = ()

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "StemCodeSession":
        return cls(
            session_id=data.get("sessionId", ""),
            provider_name=data.get("providerName", ""),
            model_id=data.get("modelId", ""),
            agent_profile_name=data.get("agentProfileName", ""),
            thinking_mode=data.get("thinkingMode", ""),
            reasoning_effort=data.get("reasoningEffort"),
            show_thinking=bool(data.get("showThinking")),
            section_title=data.get("sectionTitle", ""),
            is_resumed_section=bool(data.get("isResumedSection")),
            available_model_ids=tuple(data.get("availableModelIds") or ()),
            conversation_history=tuple(
                ConversationMessage(
                    role=item.get("role", ""),
                    content=item.get("content"),
                    reasoning_content=item.get("reasoningContent"),
                    reasoning_details_json=item.get("reasoningDetailsJson"),
                )
                for item in data.get("conversationHistory") or ()
            ),
        )


@dataclass(frozen=True)
class ToolCall:
    id: str
    name: str
    arguments_json: str = "{}"

    @property
    def arguments(self) -> Any:
        return json.loads(self.arguments_json or "{}")

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "ToolCall":
        return cls(data.get("id", ""), data.get("name", ""), data.get("argumentsJson") or "{}")

    def _to_json(self) -> dict[str, Any]:
        return {"id": self.id, "name": self.name, "argumentsJson": self.arguments_json}


@dataclass(frozen=True)
class ToolInvocationResult:
    tool_call_id: str
    tool_name: str
    status: str
    message: str
    json_result: str
    is_success: bool = True
    tool_name_recognized: bool = True

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "ToolInvocationResult":
        return cls(
            tool_call_id=data.get("toolCallId", ""),
            tool_name=data.get("toolName", ""),
            status=data.get("status", "success"),
            message=data.get("message", ""),
            json_result=data.get("jsonResult", "{}"),
            is_success=bool(data.get("isSuccess", data.get("status") == "success")),
            tool_name_recognized=bool(data.get("toolNameRecognized", True)),
        )

    def _to_json(self) -> dict[str, Any]:
        return {
            "toolCallId": self.tool_call_id,
            "toolName": self.tool_name,
            "status": _enum_value(self.status),
            "message": self.message,
            "jsonResult": self.json_result,
            "toolNameRecognized": self.tool_name_recognized,
        }


@dataclass(frozen=True)
class ToolExecutionBatchResult:
    has_failures: bool
    display_text: str
    results: tuple[ToolInvocationResult, ...]

    @classmethod
    def _from_json(cls, data: Mapping[str, Any] | None) -> "ToolExecutionBatchResult | None":
        if not data:
            return None
        return cls(
            has_failures=bool(data.get("hasFailures")),
            display_text=data.get("displayText", ""),
            results=tuple(ToolInvocationResult._from_json(item) for item in data.get("results") or ()),
        )


@dataclass(frozen=True)
class TurnMetrics:
    input_tokens: int
    output_tokens: int
    cached_input_tokens: int
    elapsed_ms: float


@dataclass(frozen=True)
class StemCodeResult:
    """The result of :meth:`StemCodeClient.run_turn`."""

    kind: str
    response_text: str
    reasoning_text: str | None = None
    tool_execution_result: ToolExecutionBatchResult | None = None
    metrics: TurnMetrics | None = None

    @classmethod
    def _from_json(cls, data: Mapping[str, Any] | None) -> "StemCodeResult | None":
        if not data:
            return None
        metrics = data.get("metrics")
        return cls(
            kind=data.get("kind", ""),
            response_text=data.get("responseText", ""),
            reasoning_text=data.get("reasoningText"),
            tool_execution_result=ToolExecutionBatchResult._from_json(data.get("toolExecutionResult")),
            metrics=TurnMetrics(
                input_tokens=int(metrics.get("inputTokens") or 0),
                output_tokens=int(metrics.get("outputTokens") or 0),
                cached_input_tokens=int(metrics.get("cachedInputTokens") or 0),
                elapsed_ms=float(metrics.get("elapsedMs") or 0),
            )
            if metrics
            else None,
        )


TurnResult = StemCodeResult


@dataclass(frozen=True)
class StemCodeCommandResult:
    """The result of :meth:`StemCodeClient.run_command`."""

    exit_requested: bool
    message: str | None
    feedback_kind: str
    replay_session: bool
    session: StemCodeSession

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "StemCodeCommandResult":
        command = data.get("command") or {}
        return cls(
            exit_requested=bool(command.get("exitRequested")),
            message=command.get("message"),
            feedback_kind=command.get("feedbackKind", ""),
            replay_session=bool(command.get("replaySession")),
            session=StemCodeSession._from_json(data.get("session") or {}),
        )


# --- Requests and responses ------------------------------------------------


@dataclass(frozen=True)
class Attachment:
    """A file or image sent with a prompt."""

    name: str
    media_type: str
    content_base64: str = ""
    text_content: str | None = None

    @classmethod
    def from_file(cls, path: str | Path, media_type: str | None = None) -> "Attachment":
        file_path = Path(path)
        data = file_path.read_bytes()
        guessed = media_type or mimetypes.guess_type(file_path.name)[0] or "application/octet-stream"
        text: str | None = None
        if guessed.startswith("text/") or guessed in {"application/json", "application/xml"}:
            text = data.decode("utf-8", errors="replace")
        return cls(file_path.name, guessed, base64.b64encode(data).decode("ascii"), text)

    @classmethod
    def from_text(cls, name: str, text: str, media_type: str = "text/plain") -> "Attachment":
        return cls(name, media_type, base64.b64encode(text.encode("utf-8")).decode("ascii"), text)

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "Attachment":
        return cls(data.get("name", ""), data.get("mediaType", ""), data.get("contentBase64", ""), data.get("textContent"))

    def _to_json(self) -> dict[str, Any]:
        return {
            "name": self.name,
            "mediaType": self.media_type,
            "contentBase64": self.content_base64,
            "textContent": self.text_content,
        }


@dataclass
class StemRunOptions:
    """Options for one agent run. ``None`` keeps the agent's configured value."""

    model_id: str | None = None
    reasoning_effort: ReasoningEffort | str | None = None
    thinking_enabled: bool | None = None
    additional_instructions: str | None = None
    response_schema: Mapping[str, Any] | str | None = None
    """JSON Schema the final answer must match (see :meth:`StemAgent.run_typed`)."""
    max_structured_output_attempts: int = 3
    on_assistant_text: Callable[[str], Any] | None = None
    """Receives assistant text as it streams for this run."""
    properties: dict[str, Any] | None = None
    """Free-form values for middleware and custom agents."""

    def _to_json(self) -> dict[str, Any]:
        return {
            "modelId": self.model_id,
            "reasoningEffort": _enum_value(self.reasoning_effort),
            "thinkingEnabled": self.thinking_enabled,
            "additionalInstructions": self.additional_instructions,
            "responseSchema": self.response_schema,
            "maxStructuredOutputAttempts": self.max_structured_output_attempts,
            "properties": self.properties,
        }

    @classmethod
    def _from_json(cls, data: Mapping[str, Any] | None) -> "StemRunOptions | None":
        if not data:
            return None
        return cls(
            model_id=data.get("modelId"),
            reasoning_effort=data.get("reasoningEffort"),
            thinking_enabled=data.get("thinkingEnabled"),
            additional_instructions=data.get("additionalInstructions"),
            response_schema=data.get("responseSchema"),
            max_structured_output_attempts=int(data.get("maxStructuredOutputAttempts") or 3),
            properties=data.get("properties"),
        )


@dataclass
class StemRequest:
    """One request to an agent."""

    prompt: str
    attachments: Sequence[Attachment] = ()
    options: StemRunOptions | None = None

    def _to_json(self) -> dict[str, Any]:
        return {
            "prompt": self.prompt,
            "attachments": [attachment._to_json() for attachment in self.attachments],
            "options": self.options._to_json() if self.options else None,
        }

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "StemRequest":
        return cls(
            prompt=data.get("prompt", ""),
            attachments=tuple(Attachment._from_json(item) for item in data.get("attachments") or ()),
            options=StemRunOptions._from_json(data.get("options")),
        )


@dataclass(frozen=True)
class StemUsage:
    input_tokens: int
    output_tokens: int
    cached_input_tokens: int = 0
    elapsed_ms: float = 0

    @property
    def total_tokens(self) -> int:
        return self.input_tokens + self.output_tokens


@dataclass
class StemResponse:
    """The completed answer from an agent run."""

    text: str
    reasoning: str | None = None
    agent_id: str | None = None
    session_id: str | None = None
    usage: StemUsage | None = None
    turn_result: StemCodeResult | None = None
    properties: dict[str, Any] = field(default_factory=dict)

    def deserialize(self, type_: Any = None) -> Any:
        """Parses :attr:`text` as JSON, into ``type_`` when given (see :func:`stemcode.parse_json_as`)."""

        from .structured import parse_json_as

        return parse_json_as(self.text, type_)

    def _to_json(self) -> dict[str, Any]:
        return {
            "text": self.text,
            "reasoning": self.reasoning,
            "agentId": self.agent_id,
            "sessionId": self.session_id,
            "usage": {
                "inputTokens": self.usage.input_tokens,
                "outputTokens": self.usage.output_tokens,
                "cachedInputTokens": self.usage.cached_input_tokens,
                "elapsedMs": self.usage.elapsed_ms,
            }
            if self.usage
            else None,
            "properties": self.properties,
        }

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "StemResponse":
        usage = data.get("usage")
        return cls(
            text=data.get("text", ""),
            reasoning=data.get("reasoning"),
            agent_id=data.get("agentId"),
            session_id=data.get("sessionId"),
            usage=StemUsage(
                input_tokens=int(usage.get("inputTokens") or 0),
                output_tokens=int(usage.get("outputTokens") or 0),
                cached_input_tokens=int(usage.get("cachedInputTokens") or 0),
                elapsed_ms=float(usage.get("elapsedMs") or 0),
            )
            if usage
            else None,
            turn_result=StemCodeResult._from_json(data.get("turnResult")),
            properties=dict(data.get("properties") or {}),
        )


@dataclass(frozen=True)
class StemTypedResponse:
    """A response whose text was parsed into a typed value."""

    response: StemResponse
    value: Any


def _response_to_json(value: Any) -> Any:
    """Accepts a StemResponse, a plain string, or a dict from user code."""

    if isinstance(value, StemResponse):
        return value._to_json()
    if isinstance(value, str) or value is None:
        return value
    if isinstance(value, Mapping):
        return dict(value)
    raise TypeError(f"Expected a StemResponse or str, got {type(value).__name__}.")


# --- Configuration -----------------------------------------------------------


@dataclass
class AgentProfile:
    """A programmatic agent profile for ``use_profile``. Tools must be listed in ``enabled_tools``."""

    name: str = "custom"
    description: str = "Custom SDK profile."
    system_prompt: str | None = None
    enabled_tools: Sequence[str] = ()
    allow_dynamic_tools: bool = False
    include_workspace_context: bool = False
    mode: str = "primary"
    edit_mode: str = "readOnly"
    shell_mode: str = "safeInspectionOnly"
    behavior_intent: str = "SDK profile; permissions are only relevant when tools are enabled."
    full_tool_output: bool | None = None
    persistence: str = "default"
    """``default`` or ``memoryOnly``."""

    def _to_json(self) -> dict[str, Any]:
        return {
            "name": self.name,
            "description": self.description,
            "systemPrompt": self.system_prompt,
            "enabledTools": list(self.enabled_tools),
            "allowDynamicTools": self.allow_dynamic_tools,
            "includeWorkspaceContext": self.include_workspace_context,
            "mode": self.mode,
            "editMode": self.edit_mode,
            "shellMode": self.shell_mode,
            "behaviorIntent": self.behavior_intent,
            "fullToolOutput": self.full_tool_output,
            "persistence": self.persistence,
        }


@dataclass
class McpServerConfiguration:
    """A Model Context Protocol server for ``add_mcp_server``. Set ``command`` (stdio) or ``url`` (HTTP)."""

    name: str
    command: str | None = None
    args: Sequence[str] | None = None
    url: str | None = None
    cwd: str | None = None
    env: Mapping[str, str] | None = None
    env_vars: Sequence[str] | None = None
    http_headers: Mapping[str, str] | None = None
    env_http_headers: Mapping[str, str] | None = None
    bearer_token_env_var: str | None = None
    enabled: bool | None = None
    required: bool | None = None
    enabled_tools: Sequence[str] | None = None
    disabled_tools: Sequence[str] | None = None
    default_tools_approval_mode: str | None = None
    tool_approval_modes: Mapping[str, str] | None = None
    startup_timeout_seconds: int | None = None
    tool_timeout_seconds: int | None = None
    source: str | None = None

    def _to_json(self) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for item in dataclasses.fields(self):
            value = getattr(self, item.name)
            if value is None:
                continue
            parts = item.name.split("_")
            key = parts[0] + "".join(part.title() for part in parts[1:])
            if isinstance(value, Mapping):
                value = dict(value)
            elif isinstance(value, (list, tuple)):
                value = list(value)
            result[key] = value
        return result


# --- Callbacks payloads ----------------------------------------------------


@dataclass(frozen=True)
class ToolApprovalRequest:
    agent_name: str
    tool_name: str
    tool_kind: str
    tool_tags: tuple[str, ...]
    subjects: tuple[str, ...]
    reason: str


@dataclass(frozen=True)
class PreparedRequestMetadata:
    """Prompt-free description of a provider request, for diagnostics."""

    provider: str
    endpoint: str | None
    model: str
    tool_count: int
    reasoning_effort: str | None
    thinking_mode: str | None
    open_ai_transport: str


@dataclass(frozen=True)
class LogEntry:
    level: str
    category: str
    message: str
    event_id: int = 0
    exception: str | None = None


@dataclass(frozen=True)
class Span:
    """A finished SDK span from the ``StemCode.Sdk`` activity source."""

    name: str
    operation_name: str
    trace_id: str
    span_id: str
    parent_span_id: str | None
    start_time_utc: str
    duration_ms: float
    status: str
    status_description: str | None
    tags: dict[str, Any]


@dataclass(frozen=True)
class AgentProfileInfo:
    name: str
    description: str
    is_subagent: bool


@dataclass(frozen=True)
class AvailableModel:
    id: str
    context_window_tokens: int | None = None
