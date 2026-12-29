"""Agents, sessions, session stores, and custom Python agents."""

from __future__ import annotations

import threading
from typing import Any, Mapping, Sequence

from ._host import host
from .client import (
    AgentMiddleware,
    CancellationSource,
    ResponseMiddleware,
    _agent_middleware_callback,
    _cancel_handle,
    _EventHub,
    _EventSource,
    _response_middleware_callback,
)
from .models import (
    Attachment,
    StemCodeSession,
    StemRequest,
    StemResponse,
    StemRunOptions,
    StemTypedResponse,
    _response_to_json,
)
from .structured import json_schema_for, parse_json_as


class StemSession:
    """One independent conversation with an agent.

    Runs on the same session execute one after another; runs on different
    sessions execute concurrently. Use :meth:`StemAgent.create_session` to make one.
    """

    def __init__(self, data: Mapping[str, Any], owned: bool = True) -> None:
        self.handle: str = data["handle"]
        self._data = dict(data)
        if owned:
            host.track(self, self.handle)

    @classmethod
    def _from_json(cls, data: Mapping[str, Any], owned: bool = True) -> "StemSession":
        return cls(data, owned)

    @property
    def id(self) -> str:
        return self._data.get("id", "")

    @property
    def agent_id(self) -> str:
        return self._data.get("agentId", "")

    @property
    def metadata(self) -> dict[str, str]:
        """A copy of the session metadata. Change it with :meth:`set_metadata`."""

        return dict(self._data.get("metadata") or {})

    @property
    def turn_count(self) -> int | None:
        """Number of turns, for sessions of agents built with ``build_agent``."""

        return self._data.get("turnCount")

    @property
    def info(self) -> StemCodeSession | None:
        """Details of the underlying client session, once it has run."""

        info = self._data.get("info")
        return StemCodeSession._from_json(info) if info else None

    @property
    def state(self) -> str | None:
        """State string of a custom-agent session."""

        return self._data.get("state")

    @property
    def is_disposed(self) -> bool:
        return bool(self._data.get("isDisposed"))

    def refresh(self) -> "StemSession":
        self._data = host.invoke("session.get", {"session": self.handle})
        return self

    def set_metadata(self, key: str, value: str | None) -> None:
        """Sets (or with ``None`` removes) a metadata value that travels with the session."""

        self._data = host.invoke("session.setMetadata", {"session": self.handle, "key": key, "value": value})

    def dispose(self) -> None:
        host.invoke("session.dispose", {"session": self.handle})
        self._data["isDisposed"] = True

    def __repr__(self) -> str:
        return f"StemSession(id={self.id!r}, agent_id={self.agent_id!r})"


class StemAgent(_EventSource):
    """An agent: anything that answers a :class:`StemRequest`.

    Built with ``StemCodeClient.builder()...build_agent()``, or subclass
    :class:`StemAgentBase` to write your own.
    """

    def __init__(self, data: Mapping[str, Any], events: _EventHub | None = None) -> None:
        self._data = dict(data)
        self._handle: str = data["handle"]
        self._events = events or _EventHub()
        host.track(self, self._handle)

    @classmethod
    def _build(cls, spec: dict[str, Any], name: str | None, id: str | None, description: str | None) -> "StemAgent":
        events = _EventHub()
        data = host.invoke(
            "agent.build",
            {"spec": spec, "name": name, "id": id, "description": description, "eventCallback": events.callback_id},
        )
        return cls(data, events)

    def _agent_handle(self) -> str:
        return self._handle

    @property
    def id(self) -> str:
        return self._data.get("id", "")

    @property
    def name(self) -> str:
        return self._data.get("name", "")

    @property
    def description(self) -> str | None:
        return self._data.get("description")

    # --- Sessions --------------------------------------------------------

    def create_session(self, cancel: CancellationSource | None = None) -> StemSession:
        return StemSession(host.invoke("agent.createSession", {"agent": self._agent_handle(), "cancel": _cancel_handle(cancel)}))

    def serialize_session(self, session: StemSession, cancel: CancellationSource | None = None) -> str:
        """Exports a session (conversation and metadata) to a portable JSON string."""

        return host.invoke(
            "agent.serializeSession",
            {"agent": self._agent_handle(), "session": session.handle, "cancel": _cancel_handle(cancel)},
        )

    def deserialize_session(self, serialized_session: str, cancel: CancellationSource | None = None) -> StemSession:
        return StemSession(
            host.invoke(
                "agent.deserializeSession",
                {"agent": self._agent_handle(), "serializedSession": serialized_session, "cancel": _cancel_handle(cancel)},
            )
        )

    def clone_session(self, session: StemSession, cancel: CancellationSource | None = None) -> StemSession:
        """Copies a session under a new id. Runs on the copy never affect the original."""

        return StemSession(
            host.invoke(
                "agent.cloneSession",
                {"agent": self._agent_handle(), "session": session.handle, "cancel": _cancel_handle(cancel)},
            )
        )

    def save_session(self, session: StemSession, store: "StemSessionStore", cancel: CancellationSource | None = None) -> None:
        host.invoke(
            "agent.saveSession",
            {"agent": self._agent_handle(), "session": session.handle, "store": store._ensure_handle(), "cancel": _cancel_handle(cancel)},
        )

    def load_session(self, session_id: str, store: "StemSessionStore", cancel: CancellationSource | None = None) -> StemSession | None:
        data = host.invoke(
            "agent.loadSession",
            {"agent": self._agent_handle(), "sessionId": session_id, "store": store._ensure_handle(), "cancel": _cancel_handle(cancel)},
        )
        return StemSession(data) if data else None

    # --- Runs ------------------------------------------------------------

    def run(
        self,
        request: StemRequest | str,
        session: StemSession | None = None,
        options: StemRunOptions | None = None,
        attachments: Sequence[Attachment] = (),
        cancel: CancellationSource | None = None,
    ) -> StemResponse:
        """Runs one request. Without ``session`` the run uses a temporary session."""

        if isinstance(request, str):
            request = StemRequest(request, tuple(attachments), options)
        elif options is not None:
            request = StemRequest(request.prompt, request.attachments, options)

        on_text = request.options.on_assistant_text if request.options else None
        stream_callback = None
        if on_text is not None:
            stream_callback = host.register(lambda kind, args: on_text(args.get("text", "")))

        try:
            result = host.invoke(
                "agent.run",
                {
                    "agent": self._agent_handle(),
                    "request": request._to_json(),
                    "session": session.handle if session else None,
                    "streamCallback": stream_callback,
                    "cancel": _cancel_handle(cancel),
                },
            )
        finally:
            host.unregister(stream_callback)

        if session is not None:
            session.refresh()
        return StemResponse._from_json(result)

    def run_typed(
        self,
        request: StemRequest | str,
        output_type: Any,
        session: StemSession | None = None,
        options: StemRunOptions | None = None,
        cancel: CancellationSource | None = None,
    ) -> StemTypedResponse:
        """Runs a request whose answer must match ``output_type``.

        ``output_type`` is a dataclass, pydantic model, TypedDict, typing
        annotation, or a JSON Schema dict. The answer is validated against the
        schema and the model is asked to fix answers that do not match (up to
        ``max_structured_output_attempts``); then it is parsed into the type.
        Raises :class:`~stemcode.StemStructuredOutputError` when it still does not match.
        """

        if isinstance(request, str):
            request = StemRequest(request)
        run_options = options or request.options or StemRunOptions()
        run_options.response_schema = json_schema_for(output_type)
        response = self.run(StemRequest(request.prompt, request.attachments, run_options), session, cancel=cancel)
        return StemTypedResponse(response, parse_json_as(response.text, output_type))

    # --- Middleware ------------------------------------------------------

    def as_builder(self) -> "StemAgentBuilder":
        """Wraps this agent with agent and response middleware."""

        return StemAgentBuilder(self)


class StemAgentBuilder:
    """Adds agent and response middleware around any agent, including custom ones."""

    def __init__(self, agent: StemAgent) -> None:
        self._agent = agent
        self._calls: list[dict[str, Any]] = []

    def use_agent_middleware(self, middleware: AgentMiddleware) -> "StemAgentBuilder":
        self._calls.append({"m": "UseAgentMiddleware", "callback": _agent_middleware_callback(middleware)})
        return self

    def use_response_middleware(self, middleware: ResponseMiddleware) -> "StemAgentBuilder":
        self._calls.append({"m": "UseResponseMiddleware", "callback": _response_middleware_callback(middleware)})
        return self

    def build(self) -> StemAgent:
        data = host.invoke("agent.wrap", {"agent": self._agent._agent_handle(), "calls": self._calls})
        wrapped = StemAgent(data, self._agent._events)
        wrapped._inner = self._agent  # keep custom agents (and their callbacks) alive
        return wrapped


class StemAgentBase(StemAgent):
    """Base class for agents written in Python.

    Implement :meth:`run_core`. Each session has a ``state`` string you can
    set in :meth:`run_core`; StemCode saves it with the session, so custom
    sessions support serialize, deserialize, clone, stores, middleware and
    workflows like built-in ones.
    """

    def __init__(self, name: str | None = None, id: str | None = None, description: str | None = None) -> None:
        self._lock = threading.Lock()
        self._events = _EventHub()
        self._handle = None  # type: ignore[assignment]
        self._data = {"name": name or type(self).__name__, "id": id, "description": description}
        self._callback: str | None = None

    def _agent_handle(self) -> str:
        if self._handle is None:
            with self._lock:
                if self._handle is None:
                    self._callback = host.register(self._dispatch)
                    data = host.invoke(
                        "agent.custom",
                        {
                            "callback": self._callback,
                            "name": self._data.get("name"),
                            "id": self._data.get("id"),
                            "description": self._data.get("description"),
                        },
                    )
                    self._data = dict(data)
                    self._handle = data["handle"]
                    host.track(self, self._handle)
        return self._handle

    @property
    def id(self) -> str:
        self._agent_handle()
        return self._data.get("id", "")

    def create_session_state(self, session_id: str) -> str | None:
        """Initial state for a new session. Override to set one."""

        return None

    def run_core(self, request: StemRequest, session: "CustomAgentSession") -> StemResponse | str:
        """Answers one request on a session this agent owns. Must be overridden."""

        raise NotImplementedError("Subclasses of StemAgentBase must implement run_core().")

    def _dispatch(self, kind: str, args: dict[str, Any]) -> Any:
        if kind == "createSession":
            return {"state": self.create_session_state(args.get("sessionId", ""))}

        session_data = args.get("session") or {}
        session = CustomAgentSession(session_data, args.get("emit"))
        response = self.run_core(StemRequest._from_json(args.get("request") or {}), session)
        return {"response": _response_to_json(response), "state": session.state, "metadata": session.metadata}


class CustomAgentSession:
    """The session view passed to :meth:`StemAgentBase.run_core`."""

    def __init__(self, data: Mapping[str, Any], emit_token: str | None) -> None:
        self.id: str = data.get("id", "")
        self.agent_id: str = data.get("agentId", "")
        self.state: str | None = data.get("state")
        self.metadata: dict[str, str] = dict(data.get("metadata") or {})
        self._emit_token = emit_token

    def emit(self, text: str) -> None:
        """Streams text to callers listening through ``StemRunOptions.on_assistant_text``."""

        if self._emit_token:
            host.invoke("next", {"token": self._emit_token, "args": {"text": text}})


# --- Session stores -------------------------------------------------------------


class StemSessionStore:
    """Storage for serialized sessions. Subclass and implement the four methods for your own storage."""

    _handle: str | None = None

    def _ensure_handle(self) -> str:
        if self._handle is None:
            callback = host.register(self._dispatch)
            self._handle = host.invoke("sessionStore.create", {"kind": "custom", "callback": callback})
            host.track(self, self._handle)
        return self._handle

    def _dispatch(self, kind: str, args: dict[str, Any]) -> Any:
        if kind == "save":
            self.save(args["sessionId"], args["serializedSession"])
            return None
        if kind == "load":
            return self.load(args["sessionId"])
        if kind == "delete":
            return bool(self.delete(args["sessionId"]))
        if kind == "list":
            return list(self.list())
        raise ValueError(f"Unknown session store operation '{kind}'.")

    def save(self, session_id: str, serialized_session: str) -> None:
        raise NotImplementedError

    def load(self, session_id: str) -> str | None:
        raise NotImplementedError

    def delete(self, session_id: str) -> bool:
        raise NotImplementedError

    def list(self) -> list[str]:
        raise NotImplementedError


class _BuiltInSessionStore(StemSessionStore):
    def __init__(self, kind: str, **args: Any) -> None:
        self._handle = host.invoke("sessionStore.create", {"kind": kind, **args})
        host.track(self, self._handle)

    def save(self, session_id: str, serialized_session: str) -> None:
        host.invoke("sessionStore.save", {"store": self._handle, "sessionId": session_id, "serializedSession": serialized_session})

    def load(self, session_id: str) -> str | None:
        return host.invoke("sessionStore.load", {"store": self._handle, "sessionId": session_id})

    def delete(self, session_id: str) -> bool:
        return bool(host.invoke("sessionStore.delete", {"store": self._handle, "sessionId": session_id}))

    def list(self) -> list[str]:
        return list(host.invoke("sessionStore.list", {"store": self._handle}) or ())


class InMemoryStemSessionStore(_BuiltInSessionStore):
    """Process-local session store."""

    def __init__(self) -> None:
        super().__init__("memory")


class FileStemSessionStore(_BuiltInSessionStore):
    """Stores each session as a JSON file in ``directory``. Writes are atomic."""

    def __init__(self, directory: str) -> None:
        super().__init__("file", directory=str(directory))
