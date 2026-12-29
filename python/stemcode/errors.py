"""Exceptions raised by the StemCode Python SDK."""

from __future__ import annotations

from typing import Any, Callable


class StemCodeError(Exception):
    """A StemCode SDK call failed in .NET.

    ``error_type`` is a short category (``argument``, ``disposed``, ``callback``,
    ...) and ``dotnet_type`` the full name of the .NET exception.
    """

    def __init__(
        self,
        message: str,
        error_type: str = "error",
        dotnet_type: str | None = None,
        details: dict[str, Any] | None = None,
    ) -> None:
        super().__init__(message)
        self.message = message
        self.error_type = error_type
        self.dotnet_type = dotnet_type
        self.details = details or {}


class StemStructuredOutputError(StemCodeError):
    """The answer did not match the requested JSON Schema after every attempt."""

    @property
    def response_text(self) -> str:
        return str(self.details.get("responseText", ""))

    @property
    def errors(self) -> list[str]:
        return list(self.details.get("errors") or [])


class StemWorkflowError(StemCodeError):
    """A workflow step failed. ``checkpoint`` is the last checkpoint before the failing round."""

    def __init__(self, *args: Any, checkpoint: Any = None, **kwargs: Any) -> None:
        super().__init__(*args, **kwargs)
        self.checkpoint = checkpoint

    @property
    def executor_id(self) -> str:
        return str(self.details.get("executorId", ""))


class StemCodeInteractionRequiredError(StemCodeError):
    """The agent needed interactive input and no interaction handler was configured."""


class StemCodeCanceledError(StemCodeError):
    """The operation was canceled through a :class:`~stemcode.CancellationSource`."""


_ERROR_TYPES: dict[str, type[StemCodeError]] = {
    "structuredOutput": StemStructuredOutputError,
    "workflow": StemWorkflowError,
    "interactionRequired": StemCodeInteractionRequiredError,
    "canceled": StemCodeCanceledError,
}


def _error_from_envelope(
    error: dict[str, Any],
    take_failure: Callable[[str | None], BaseException | None],
) -> BaseException:
    error_type = str(error.get("type") or "error")
    details = error.get("details") or {}
    message = str(error.get("message") or "StemCode SDK call failed.")

    # The failure started in Python code: hand back the original exception.
    original = take_failure(details.get("callbackErrorType"))

    exception_type = _ERROR_TYPES.get(error_type, StemCodeError)
    if exception_type is StemWorkflowError:
        from .workflows import StemWorkflowCheckpoint

        checkpoint = details.get("checkpoint")
        exception: StemCodeError = StemWorkflowError(
            message,
            error_type,
            error.get("dotnetType"),
            details,
            checkpoint=StemWorkflowCheckpoint._from_json(checkpoint) if checkpoint else None,
        )
        if original is not None:
            exception.__cause__ = original
        return exception

    if original is not None:
        return original

    return exception_type(message, error_type, error.get("dotnetType"), details)
