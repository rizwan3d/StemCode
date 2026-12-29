"""The channel between Python and the StemCode .NET interop host.

Every SDK call is a JSON request to ``StemCode.Sdk.Interop.StemInteropHost``.
Code that runs in Python (tools, middleware, workflow steps, custom agents,
stores, event listeners) is registered here as a callback; .NET reaches it
through one dispatcher function.
"""

from __future__ import annotations

import itertools
import json
import os
import threading
import weakref
from typing import Any, Callable

from ._runtime import load_stemcode
from .errors import _error_from_envelope

CallbackFn = Callable[[str, dict[str, Any]], Any]

_PROTOCOL_VERSION = 1


class _Host:
    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._loaded = False
        self._callbacks: dict[str, CallbackFn] = {}
        self._failures: dict[str, BaseException] = {}
        self._ids = itertools.count(1)
        self._invoke_async: Callable[[str], Any] | None = None
        self._dispatcher: Any = None
        self.info: dict[str, Any] = {}

    # --- Loading ---------------------------------------------------------

    def ensure_loaded(self, runtime_path: str | os.PathLike[str] | None = None) -> None:
        if self._loaded:
            return

        with self._lock:
            if self._loaded:
                return

            load_stemcode(runtime_path)
            from System import AppDomain, Array, Func, Object, String  # type: ignore
            from System.Threading.Tasks import Task  # type: ignore

            # Resolve the host by reflection: ``import StemCode`` could pick up a
            # same-named folder on sys.path (a namespace package) instead.
            host_type = None
            for assembly in AppDomain.CurrentDomain.GetAssemblies():
                if assembly.GetName().Name == "StemCode":
                    host_type = assembly.GetType("StemCode.Sdk.Interop.StemInteropHost")
                    if host_type is not None:
                        break
            if host_type is None:
                raise RuntimeError(
                    "The loaded StemCode.dll has no interop host. Install a StemCode runtime that matches this package."
                )

            task_from_result = Task.FromResult[String]

            def dispatch(message: str) -> Any:
                return task_from_result(self._dispatch(str(message)))

            self._dispatcher = Func[String, Task[String]](dispatch)
            host_type.GetMethod("SetDispatcher").Invoke(None, Array[Object]([self._dispatcher]))
            invoke_method = host_type.GetMethod("InvokeAsync")
            self._invoke_async = lambda request: invoke_method.Invoke(None, Array[Object]([request]))
            self._loaded = True

        self.info = self.invoke("info")
        if self.info.get("protocolVersion") != _PROTOCOL_VERSION:
            raise RuntimeError(
                "The loaded StemCode.dll speaks interop protocol "
                f"{self.info.get('protocolVersion')}, but this package needs {_PROTOCOL_VERSION}. "
                "Install matching versions of stemcode-sdk and the StemCode runtime."
            )

    # --- Requests --------------------------------------------------------

    def invoke(self, op: str, args: dict[str, Any] | None = None) -> Any:
        self.ensure_loaded()
        request = json.dumps({"op": op, "args": _drop_none(args or {})}, default=_json_default)
        task = self._invoke_async(request)
        while not task.Wait(50):
            pass

        envelope = json.loads(str(task.Result))
        if envelope.get("ok"):
            return envelope.get("result")

        raise _error_from_envelope(envelope.get("error") or {}, self._take_failure)

    # --- Callbacks -------------------------------------------------------

    def register(self, fn: CallbackFn) -> str:
        callback_id = f"py{next(self._ids)}"
        self._callbacks[callback_id] = fn
        return callback_id

    def unregister(self, callback_id: str | None) -> None:
        if callback_id:
            self._callbacks.pop(callback_id, None)

    def _dispatch(self, message: str) -> str:
        try:
            payload = json.loads(message)
            fn = self._callbacks.get(payload.get("callback"))
            if fn is None:
                raise RuntimeError("The callback is no longer registered.")

            result = fn(payload.get("kind", ""), payload.get("args") or {})
            return json.dumps({"ok": True, "result": result}, default=_json_default)
        except BaseException as exc:  # noqa: BLE001 - every failure must reach .NET
            failure_id = f"py-error-{next(self._ids)}"
            with self._lock:
                self._failures[failure_id] = exc
                if len(self._failures) > 256:
                    self._failures.pop(next(iter(self._failures)))

            return json.dumps(
                {"ok": False, "error": {"message": str(exc) or type(exc).__name__, "type": failure_id}}
            )

    def _take_failure(self, failure_id: str | None) -> BaseException | None:
        if not failure_id:
            return None
        with self._lock:
            return self._failures.pop(failure_id, None)

    # --- Handles ---------------------------------------------------------

    def track(self, owner: object, *handles: str | None) -> None:
        """Releases .NET handles when ``owner`` is garbage collected."""

        live = [handle for handle in handles if handle]
        if live:
            weakref.finalize(owner, _release_quietly, live)


host = _Host()


def _release_quietly(handles: list[str]) -> None:
    try:
        if host._loaded:
            host.invoke("release", {"handles": handles})
    except Exception:  # pragma: no cover - interpreter shutdown
        pass


def _drop_none(value: Any) -> Any:
    if isinstance(value, dict):
        return {key: _drop_none(item) for key, item in value.items() if item is not None}
    if isinstance(value, list):
        return [_drop_none(item) for item in value]
    return value


def _json_default(value: Any) -> Any:
    to_json = getattr(value, "_to_json", None)
    if callable(to_json):
        return to_json()
    if hasattr(value, "model_dump"):
        return value.model_dump(mode="json")
    if hasattr(value, "__dataclass_fields__"):
        import dataclasses

        return dataclasses.asdict(value)
    if isinstance(value, (set, frozenset, tuple)):
        return list(value)
    if hasattr(value, "value") and hasattr(value, "name"):
        return value.value
    raise TypeError(f"Object of type {type(value).__name__} is not JSON serializable")
