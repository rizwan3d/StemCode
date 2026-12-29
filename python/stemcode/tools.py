"""Custom tools implemented in Python."""

from __future__ import annotations

import inspect
import json
from dataclasses import dataclass, field
from typing import Any, Callable, Mapping, Sequence

from ._host import _json_default, host
from .models import ToolResultStatus


@dataclass(frozen=True)
class ToolContext:
    """Where and why a tool is being called."""

    tool_call_id: str
    tool_name: str
    session_id: str
    workspace_path: str
    working_directory: str
    execution_phase: str


@dataclass(frozen=True)
class ToolResult:
    """An explicit tool result. Handlers may also return a string, dict, or list."""

    status: ToolResultStatus | str = ToolResultStatus.SUCCESS
    message: str = "Tool completed."
    json_result: str = "{}"

    @classmethod
    def success(cls, message: str, data: Any = None) -> "ToolResult":
        return cls(ToolResultStatus.SUCCESS, message, _dump(data if data is not None else {"result": message}))

    @classmethod
    def error(cls, message: str, data: Any = None) -> "ToolResult":
        return cls(ToolResultStatus.EXECUTION_ERROR, message, _dump(data if data is not None else {"error": message}))

    @classmethod
    def invalid_arguments(cls, message: str, data: Any = None) -> "ToolResult":
        return cls(ToolResultStatus.INVALID_ARGUMENTS, message, _dump(data if data is not None else {"error": message}))

    @classmethod
    def permission_denied(cls, message: str, data: Any = None) -> "ToolResult":
        return cls(ToolResultStatus.PERMISSION_DENIED, message, _dump(data if data is not None else {"error": message}))

    def _to_json(self) -> dict[str, Any]:
        status = self.status.value if isinstance(self.status, ToolResultStatus) else str(self.status)
        return {"status": status, "message": self.message, "jsonResult": self.json_result}


ToolHandler = Callable[..., Any]


@dataclass
class Tool:
    """A tool the agent can call. ``handler(arguments)`` or ``handler(arguments, context)``.

    The tool only runs when the active profile enables it: use
    ``use_profile(AgentProfile(enabled_tools=[name]))`` or a profile that
    allows dynamic tools.
    """

    name: str
    description: str
    handler: ToolHandler
    schema: Mapping[str, Any] = field(default_factory=lambda: {"type": "object", "properties": {}})
    approval_mode: str = "automatic"
    """``automatic`` or ``requireApproval``."""
    tags: Sequence[str] = ("custom",)
    permission_requirements: Mapping[str, Any] | None = None
    """Full permission requirements JSON, overriding ``approval_mode`` and ``tags``."""
    _callback: str | None = field(default=None, init=False, repr=False)

    def _to_spec(self) -> dict[str, Any]:
        if self._callback is None:
            self._callback = host.register(self._invoke)
        return {
            "name": self.name,
            "description": self.description,
            "schema": dict(self.schema),
            "approvalMode": self.approval_mode,
            "tags": list(self.tags),
            "permissionRequirements": dict(self.permission_requirements) if self.permission_requirements else None,
            "callback": self._callback,
        }

    def _invoke(self, kind: str, args: dict[str, Any]) -> Any:
        context = ToolContext(
            tool_call_id=args.get("toolCallId", ""),
            tool_name=args.get("toolName", self.name),
            session_id=args.get("sessionId", ""),
            workspace_path=args.get("workspacePath", ""),
            working_directory=args.get("workingDirectory", ""),
            execution_phase=args.get("executionPhase", "execution"),
        )
        arguments = args.get("arguments") or {}
        result = _call_flexible(self.handler, arguments, context)
        return _normalize_result(self.name, result)


def tool(
    name: str | None = None,
    description: str | None = None,
    schema: Mapping[str, Any] | None = None,
    approval_mode: str = "automatic",
    tags: Sequence[str] = ("custom",),
) -> Callable[[ToolHandler], Tool]:
    """Decorator that turns a function into a :class:`Tool` (name and description default to the function's)."""

    def decorate(fn: ToolHandler) -> Tool:
        return Tool(
            name=name or fn.__name__,
            description=description or inspect.getdoc(fn) or fn.__name__,
            handler=fn,
            schema=schema or {"type": "object", "properties": {}},
            approval_mode=approval_mode,
            tags=tags,
        )

    return decorate


@dataclass(frozen=True)
class DynamicToolProviderStatus:
    name: str
    kind: str = "custom"
    enabled: bool = True
    is_available: bool = True
    tool_count: int = 0
    details: str | None = None

    def _to_json(self) -> dict[str, Any]:
        return {
            "name": self.name,
            "kind": self.kind,
            "enabled": self.enabled,
            "isAvailable": self.is_available,
            "toolCount": self.tool_count,
            "details": self.details,
        }


class DynamicToolProvider:
    """A tool set that can change while agents run. Call :meth:`update` to replace it."""

    def __init__(self, tools: Sequence[Tool] = (), statuses: Sequence[DynamicToolProviderStatus] = ()) -> None:
        self._tools = list(tools)
        self._statuses = list(statuses)
        self._handle: str | None = None

    def update(self, tools: Sequence[Tool], statuses: Sequence[DynamicToolProviderStatus] = ()) -> None:
        self._tools = list(tools)
        self._statuses = list(statuses)
        if self._handle is not None:
            host.invoke("toolProvider.update", {"provider": self._handle, **self._spec()})

    def _ensure_handle(self) -> str:
        if self._handle is None:
            self._handle = host.invoke("toolProvider.create", self._spec())
            host.track(self, self._handle)
        return self._handle

    def _spec(self) -> dict[str, Any]:
        return {
            "tools": [item._to_spec() for item in self._tools],
            "statuses": [status._to_json() for status in self._statuses],
        }


def _call_flexible(fn: Callable[..., Any], *args: Any) -> Any:
    """Calls ``fn`` with as many leading positional arguments as it accepts."""

    try:
        signature = inspect.signature(fn)
    except (TypeError, ValueError):
        return fn(*args)

    params = list(signature.parameters.values())
    if any(param.kind == inspect.Parameter.VAR_POSITIONAL for param in params):
        return fn(*args)
    positional = [
        param
        for param in params
        if param.kind in (inspect.Parameter.POSITIONAL_ONLY, inspect.Parameter.POSITIONAL_OR_KEYWORD)
    ]
    return fn(*args[: len(positional)])


def _normalize_result(tool_name: str, result: Any) -> dict[str, Any]:
    if isinstance(result, ToolResult):
        return result._to_json()
    if result is None:
        return ToolResult.success(f"Tool '{tool_name}' completed.")._to_json()
    if isinstance(result, str):
        return ToolResult.success(result)._to_json()
    return ToolResult(ToolResultStatus.SUCCESS, f"Tool '{tool_name}' completed.", _dump(result))._to_json()


def _dump(value: Any) -> str:
    return json.dumps(value, default=_json_default)
