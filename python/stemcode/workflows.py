"""Workflows: graphs of steps with parallel stages, branches, loops, checkpoints, and pauses for outside input.

Steps written in Python exchange JSON values (str, int, float, bool, None,
list, dict). Agent steps take text and return text.
"""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any, Callable, Mapping, Sequence

from ._host import host
from .client import CancellationSource, _cancel_handle
from .models import StemRunOptions
from .tools import _call_flexible


class _Suspend(Exception):
    def __init__(self, key: str, prompt: str | None) -> None:
        super().__init__(key)
        self.key = key
        self.prompt = prompt


class StemWorkflowContext:
    """What a step can see and do while it runs."""

    def __init__(self, data: Mapping[str, Any]) -> None:
        self.run_id: str = data.get("runId", "")
        self.executor_id: str = data.get("executorId", "")
        self.superstep: int = int(data.get("superstep") or 0)
        self.shared_state: dict[str, str] = dict(data.get("sharedState") or {})
        """String values shared by every step of the run and saved with checkpoints. Changes are kept."""
        self._responses: dict[str, str] = dict(data.get("responses") or {})

    def request_input(self, key: str, prompt: str | None = None) -> str:
        """Returns the outside answer for ``key``. Without one the run suspends with this request,
        and the step runs again from the start once the run is resumed with an answer."""

        if key in self._responses:
            return self._responses[key]
        raise _Suspend(key, prompt)


class StemExecutor:
    """One step of a workflow. Create steps with :meth:`create`, :meth:`join`, or :meth:`from_agent`."""

    def __init__(self, data: Mapping[str, Any], keep_alive: Any = None) -> None:
        self.handle: str = data["handle"]
        self.id: str = data["id"]
        self.kind: str = data["kind"]
        self._keep_alive = keep_alive
        host.track(self, self.handle)

    @staticmethod
    def create(id: str, fn: Callable[..., Any]) -> "StemExecutor":
        """A step from ``fn(input)`` or ``fn(input, context)``."""

        callback = host.register(_step_callback(fn))
        return StemExecutor(host.invoke("executor.create", {"kind": "function", "id": id, "callback": callback}), fn)

    @staticmethod
    def join(id: str, fn: Callable[..., Any]) -> "StemExecutor":
        """A fan-in step: ``fn(items)`` or ``fn(items, context)`` gets every source's output, in source order."""

        callback = host.register(_step_callback(fn))
        return StemExecutor(host.invoke("executor.create", {"kind": "join", "id": id, "callback": callback}), fn)

    @staticmethod
    def from_agent(
        agent: Any,
        id: str | None = None,
        prompt_template: Callable[[str], str] | None = None,
        run_options: StemRunOptions | None = None,
    ) -> "StemExecutor":
        """Runs an agent as a text-in, text-out step on a fresh session per run. As a fan-in target,
        the sources' outputs are combined under a heading per source step."""

        template = None
        if prompt_template is not None:
            template = host.register(lambda kind, args: prompt_template(args.get("input", "")))
        data = host.invoke(
            "executor.create",
            {
                "kind": "agent",
                "id": id or agent.name,
                "agent": agent._agent_handle(),
                "promptTemplate": template,
                "runOptions": run_options._to_json() if run_options else None,
            },
        )
        return StemExecutor(data, agent)

    def __repr__(self) -> str:
        return f"StemExecutor(id={self.id!r}, kind={self.kind!r})"


def _step_callback(fn: Callable[..., Any]) -> Callable[[str, dict[str, Any]], Any]:
    def invoke(kind: str, args: dict[str, Any]) -> Any:
        context = StemWorkflowContext(args.get("context") or {})
        try:
            output = _call_flexible(fn, args.get("input"), context)
        except _Suspend as suspend:
            return {"suspend": {"key": suspend.key, "prompt": suspend.prompt}, "sharedState": context.shared_state}
        return {"output": output, "sharedState": context.shared_state}

    return invoke


class StemWorkflowBuilder:
    """Connects steps into a workflow. Edges are checked when they are added."""

    def __init__(self, name: str | None = None) -> None:
        self.name = name or "workflow"
        self._handle: str = host.invoke("workflowBuilder.create", {"name": name})
        self._keep_alive: list[Any] = []
        host.track(self, self._handle)

    def _apply(self, call: dict[str, Any], *keep: Any) -> "StemWorkflowBuilder":
        host.invoke("workflowBuilder.apply", {"builder": self._handle, "call": call})
        self._keep_alive.extend(keep)
        return self

    def add_executor(self, executor: StemExecutor) -> "StemWorkflowBuilder":
        """Adds a sequential stage. After :meth:`add_parallel` it joins the parallel outputs."""

        return self._apply({"m": "AddExecutor", "executor": executor.handle}, executor)

    def add_parallel(self, *executors: StemExecutor) -> "StemWorkflowBuilder":
        """Adds a stage whose steps all get the previous output and run at the same time."""

        return self._apply({"m": "AddParallel", "executors": [item.handle for item in executors]}, *executors)

    def set_start(self, executor: StemExecutor) -> "StemWorkflowBuilder":
        return self._apply({"m": "SetStart", "executor": executor.handle}, executor)

    def add_edge(
        self,
        source: StemExecutor,
        target: StemExecutor,
        condition: Callable[[Any], bool] | None = None,
    ) -> "StemWorkflowBuilder":
        """Sends ``source`` outputs to ``target`` (only when ``condition(value)`` is true). Edges may form loops."""

        condition_id = None
        if condition is not None:
            condition_id = host.register(lambda kind, args: bool(condition(args.get("value"))))
        return self._apply(
            {"m": "AddEdge", "from": source.handle, "to": target.handle, "condition": condition_id},
            source,
            target,
            condition,
        )

    def add_fan_out(self, source: StemExecutor, *targets: StemExecutor) -> "StemWorkflowBuilder":
        return self._apply({"m": "AddFanOut", "from": source.handle, "to": [item.handle for item in targets]}, source, *targets)

    def add_fan_in(self, sources: Sequence[StemExecutor], target: StemExecutor) -> "StemWorkflowBuilder":
        """Waits for every source, then sends their outputs together to a join step or an agent step."""

        return self._apply({"m": "AddFanIn", "from": [item.handle for item in sources], "to": target.handle}, *sources, target)

    def build(self) -> "StemWorkflow":
        data = host.invoke("workflowBuilder.build", {"builder": self._handle})
        return StemWorkflow(data, list(self._keep_alive))


@dataclass(frozen=True)
class StemWorkflowOutput:
    executor_id: str
    value: Any


@dataclass(frozen=True)
class StemWorkflowInputRequest:
    key: str
    executor_id: str
    prompt: str | None


@dataclass(frozen=True)
class StemWorkflowEvent:
    kind: str
    """``executorStarted``, ``executorCompleted``, ``executorSuspended``, ``superstepCompleted``, ``checkpointSaved``."""
    run_id: str
    superstep: int
    executor_id: str | None = None
    value: Any = None


class StemWorkflowCheckpoint:
    """The state of a run after a round of steps. Resume from it, or serialize it to keep it."""

    def __init__(self, data: Mapping[str, Any]) -> None:
        self.handle: str = data["handle"]
        self.checkpoint_id: str = data.get("checkpointId", "")
        self.workflow_name: str = data.get("workflowName", "")
        self.run_id: str = data.get("runId", "")
        self.superstep: int = int(data.get("superstep") or 0)
        self.is_suspended: bool = bool(data.get("isSuspended"))
        self.created_at_utc: str = data.get("createdAtUtc", "")
        host.track(self, self.handle)

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "StemWorkflowCheckpoint":
        return cls(data)

    def __repr__(self) -> str:
        return f"StemWorkflowCheckpoint(run_id={self.run_id!r}, superstep={self.superstep})"


@dataclass(frozen=True)
class StemWorkflowRunResult:
    run_id: str
    status: str
    """``completed`` or ``suspended``."""
    outputs: tuple[StemWorkflowOutput, ...]
    pending_requests: tuple[StemWorkflowInputRequest, ...]
    checkpoint: StemWorkflowCheckpoint

    @property
    def is_suspended(self) -> bool:
        return self.status == "suspended"

    def get_output(self, executor_id: str | None = None) -> Any:
        """The single output (or the output of ``executor_id``)."""

        outputs = [item for item in self.outputs if executor_id is None or item.executor_id == executor_id]
        if len(outputs) != 1:
            raise ValueError(f"Expected exactly one output, found {len(outputs)}.")
        return outputs[0].value

    @classmethod
    def _from_json(cls, data: Mapping[str, Any]) -> "StemWorkflowRunResult":
        return cls(
            run_id=data.get("runId", ""),
            status=data.get("status", ""),
            outputs=tuple(StemWorkflowOutput(item.get("executorId", ""), item.get("value")) for item in data.get("outputs") or ()),
            pending_requests=tuple(
                StemWorkflowInputRequest(item.get("key", ""), item.get("executorId", ""), item.get("prompt"))
                for item in data.get("pendingRequests") or ()
            ),
            checkpoint=StemWorkflowCheckpoint(data["checkpoint"]),
        )


class StemWorkflowCheckpointStore:
    """Storage for checkpoints. Subclass and implement ``save``, ``load`` and ``list``."""

    _handle: str | None = None

    def _ensure_handle(self) -> str:
        if self._handle is None:
            callback = host.register(self._dispatch)
            self._handle = host.invoke("checkpointStore.create", {"kind": "custom", "callback": callback})
            host.track(self, self._handle)
        return self._handle

    def _dispatch(self, kind: str, args: dict[str, Any]) -> Any:
        if kind == "save":
            self.save(args["runId"], args["checkpointId"], args["serializedCheckpoint"])
            return None
        if kind == "load":
            return self.load(args["runId"], args["checkpointId"])
        if kind == "list":
            return list(self.list(args["runId"]))
        raise ValueError(f"Unknown checkpoint store operation '{kind}'.")

    def save(self, run_id: str, checkpoint_id: str, serialized_checkpoint: str) -> None:
        raise NotImplementedError

    def load(self, run_id: str, checkpoint_id: str) -> str | None:
        raise NotImplementedError

    def list(self, run_id: str) -> list[str]:
        raise NotImplementedError


class InMemoryStemWorkflowCheckpointStore(StemWorkflowCheckpointStore):
    """Process-local checkpoint store."""

    def __init__(self) -> None:
        self._handle = host.invoke("checkpointStore.create", {"kind": "memory"})
        host.track(self, self._handle)

    def save(self, run_id: str, checkpoint_id: str, serialized_checkpoint: str) -> None:
        host.invoke(
            "checkpointStore.save",
            {"store": self._handle, "runId": run_id, "checkpointId": checkpoint_id, "serializedCheckpoint": serialized_checkpoint},
        )

    def load(self, run_id: str, checkpoint_id: str) -> str | None:
        return host.invoke("checkpointStore.load", {"store": self._handle, "runId": run_id, "checkpointId": checkpoint_id})

    def list(self, run_id: str) -> list[str]:
        return list(host.invoke("checkpointStore.list", {"store": self._handle, "runId": run_id}) or ())


@dataclass
class StemWorkflowRunOptions:
    checkpoint_store: StemWorkflowCheckpointStore | None = None
    """Saves a checkpoint after every round. ``None`` keeps checkpoints in memory only."""
    max_supersteps: int = 100
    """Stops runaway loops."""
    on_event: Callable[[StemWorkflowEvent], Any] | None = None
    run_id: str | None = None
    _callbacks: list[str] = field(default_factory=list, init=False, repr=False)

    def _to_json(self) -> dict[str, Any]:
        event_callback = None
        if self.on_event is not None:
            on_event = self.on_event

            def invoke(kind: str, args: dict[str, Any]) -> None:
                on_event(
                    StemWorkflowEvent(
                        kind=args.get("kind", ""),
                        run_id=args.get("runId", ""),
                        superstep=int(args.get("superstep") or 0),
                        executor_id=args.get("executorId"),
                        value=args.get("value"),
                    )
                )

            event_callback = host.register(invoke)
            self._callbacks.append(event_callback)
        return {
            "checkpointStore": self.checkpoint_store._ensure_handle() if self.checkpoint_store else None,
            "maxSupersteps": self.max_supersteps,
            "eventCallback": event_callback,
            "runId": self.run_id,
        }

    def _release(self) -> None:
        for callback in self._callbacks:
            host.unregister(callback)
        self._callbacks.clear()


class StemWorkflow:
    """An executable workflow. Build one with :class:`StemWorkflowBuilder`."""

    def __init__(self, data: Mapping[str, Any], keep_alive: list[Any]) -> None:
        self.handle: str = data["handle"]
        self.name: str = data.get("name", "")
        self.start: str = data.get("start", "")
        self.executor_ids: tuple[str, ...] = tuple(data.get("executors") or ())
        self._keep_alive = keep_alive
        host.track(self, self.handle)

    def _run(self, op: str, args: dict[str, Any], options: StemWorkflowRunOptions | None, cancel: CancellationSource | None) -> StemWorkflowRunResult:
        options = options or StemWorkflowRunOptions()
        try:
            result = host.invoke(
                op,
                {"workflow": self.handle, "options": options._to_json(), "cancel": _cancel_handle(cancel), **args},
            )
        finally:
            options._release()
        return StemWorkflowRunResult._from_json(result)

    def run(
        self,
        input: Any,
        options: StemWorkflowRunOptions | None = None,
        cancel: CancellationSource | None = None,
    ) -> StemWorkflowRunResult:
        """Starts a new run with a JSON value as input."""

        return self._run("workflow.run", {"input": input}, options, cancel)

    def resume(
        self,
        checkpoint: StemWorkflowCheckpoint,
        responses: Mapping[str, str] | None = None,
        options: StemWorkflowRunOptions | None = None,
        cancel: CancellationSource | None = None,
    ) -> StemWorkflowRunResult:
        """Continues from a checkpoint, answering pending input requests by key. Also retries after a failure."""

        return self._run("workflow.resume", {"checkpoint": checkpoint.handle, "responses": dict(responses or {})}, options, cancel)

    def resume_from_store(
        self,
        run_id: str,
        checkpoint_id: str,
        store: StemWorkflowCheckpointStore,
        responses: Mapping[str, str] | None = None,
        options: StemWorkflowRunOptions | None = None,
        cancel: CancellationSource | None = None,
    ) -> StemWorkflowRunResult:
        return self._run(
            "workflow.resumeFromStore",
            {"runId": run_id, "checkpointId": checkpoint_id, "store": store._ensure_handle(), "responses": dict(responses or {})},
            options,
            cancel,
        )

    def serialize_checkpoint(self, checkpoint: StemWorkflowCheckpoint) -> str:
        return host.invoke("workflow.serializeCheckpoint", {"workflow": self.handle, "checkpoint": checkpoint.handle})

    def deserialize_checkpoint(self, serialized_checkpoint: str) -> StemWorkflowCheckpoint:
        return StemWorkflowCheckpoint(
            host.invoke("workflow.deserializeCheckpoint", {"workflow": self.handle, "serializedCheckpoint": serialized_checkpoint})
        )
