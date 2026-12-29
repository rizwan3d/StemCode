"""JSON Schema generation and parsing for typed agent output (``run_typed``)."""

from __future__ import annotations

import dataclasses
import enum
import json
import re
import types
import typing
from typing import Any, Mapping


def json_schema_for(type_: Any) -> dict[str, Any]:
    """Returns a JSON Schema for a pydantic model, dataclass, TypedDict, or typing annotation.

    A ``dict`` is returned unchanged, so callers can pass a ready schema.
    """

    if isinstance(type_, Mapping):
        return dict(type_)
    if hasattr(type_, "model_json_schema"):
        return type_.model_json_schema()
    return _schema(type_, set())


def parse_json_as(text: str, type_: Any = None) -> Any:
    """Parses an agent answer as JSON (whole text, a fenced block, or the outermost value) into ``type_``."""

    data = json.loads(_extract_json(text))
    if type_ is None or isinstance(type_, Mapping):
        return data
    if hasattr(type_, "model_validate"):
        return type_.model_validate(data)
    return _convert(data, type_)


def _extract_json(text: str) -> str:
    stripped = text.strip()
    try:
        json.loads(stripped)
        return stripped
    except ValueError:
        pass

    fenced = re.search(r"```(?:json)?\s*(.*?)```", stripped, re.DOTALL)
    if fenced:
        return fenced.group(1).strip()

    starts = [index for index in (stripped.find("{"), stripped.find("[")) if index >= 0]
    if starts:
        start = min(starts)
        end = max(stripped.rfind("}"), stripped.rfind("]"))
        if end > start:
            return stripped[start : end + 1]
    return stripped


_PRIMITIVES: dict[Any, dict[str, Any]] = {
    str: {"type": "string"},
    int: {"type": "integer"},
    float: {"type": "number"},
    bool: {"type": "boolean"},
    type(None): {"type": "null"},
    Any: {},
}


def _schema(type_: Any, seen: set[Any]) -> dict[str, Any]:
    if type_ in _PRIMITIVES:
        return dict(_PRIMITIVES[type_])

    origin = typing.get_origin(type_)
    args = typing.get_args(type_)

    if origin is typing.Annotated:
        return _schema(args[0], seen)
    if origin in (typing.Union, types.UnionType):
        options = [_schema(arg, seen) for arg in args]
        return {"anyOf": options}
    if origin is typing.Literal:
        return {"enum": list(args)}
    if origin in (list, tuple, set, frozenset, typing.Sequence, typing.Iterable) or type_ in (list, tuple, set):
        item = args[0] if args else Any
        return {"type": "array", "items": _schema(item, seen)}
    if origin in (dict, typing.Mapping) or type_ is dict:
        value = args[1] if len(args) == 2 else Any
        return {"type": "object", "additionalProperties": _schema(value, seen)}
    if isinstance(type_, type) and issubclass(type_, enum.Enum):
        return {"enum": [member.value for member in type_]}

    if dataclasses.is_dataclass(type_) or _is_typed_dict(type_):
        if type_ in seen:
            return {"type": "object"}
        seen = seen | {type_}
        hints = typing.get_type_hints(type_, include_extras=True)
        if dataclasses.is_dataclass(type_):
            names = [item.name for item in dataclasses.fields(type_)]
            required = [
                item.name
                for item in dataclasses.fields(type_)
                if item.default is dataclasses.MISSING and item.default_factory is dataclasses.MISSING
            ]
        else:
            names = list(hints)
            required = sorted(getattr(type_, "__required_keys__", names))
        return {
            "type": "object",
            "properties": {name: _schema(hints[name], seen) for name in names},
            "required": required,
            "additionalProperties": False,
        }

    raise TypeError(f"Cannot build a JSON Schema for {type_!r}. Pass a dataclass, a pydantic model, or a schema dict.")


def _is_typed_dict(type_: Any) -> bool:
    return isinstance(type_, type) and issubclass(type_, dict) and hasattr(type_, "__annotations__") and hasattr(type_, "__total__")


def _convert(data: Any, type_: Any) -> Any:
    if type_ in (Any, None) or data is None:
        return data
    if type_ in (str, int, float, bool):
        return type_(data)

    origin = typing.get_origin(type_)
    args = typing.get_args(type_)

    if origin is typing.Annotated:
        return _convert(data, args[0])
    if origin in (typing.Union, types.UnionType):
        for arg in args:
            if arg is type(None):
                continue
            try:
                return _convert(data, arg)
            except (TypeError, ValueError, KeyError):
                continue
        return data
    if origin is typing.Literal:
        return data
    if origin in (list, typing.Sequence, typing.Iterable) or type_ is list:
        return [_convert(item, args[0] if args else Any) for item in data]
    if origin in (tuple, set, frozenset):
        container = origin
        return container(_convert(item, args[0] if args else Any) for item in data)
    if origin in (dict, typing.Mapping) or type_ is dict:
        value_type = args[1] if len(args) == 2 else Any
        return {key: _convert(value, value_type) for key, value in data.items()}
    if isinstance(type_, type) and issubclass(type_, enum.Enum):
        return type_(data)
    if dataclasses.is_dataclass(type_):
        hints = typing.get_type_hints(type_)
        values = {
            item.name: _convert(data[item.name], hints[item.name])
            for item in dataclasses.fields(type_)
            if item.name in data
        }
        return type_(**values)
    if _is_typed_dict(type_):
        return dict(data)
    return data
