"""Discovery helpers: agent profiles and provider models."""

from __future__ import annotations

from ._host import host
from .models import AgentProfileInfo, AvailableModel, OpenAiTransport, _enum_value


def list_agent_profiles(workspace_root: str | None = None) -> list[AgentProfileInfo]:
    """Built-in agent profiles, plus the workspace's custom profiles when ``workspace_root`` is given."""

    return [
        AgentProfileInfo(item.get("name", ""), item.get("description", ""), bool(item.get("isSubagent")))
        for item in host.invoke("profiles.list", {"workspaceRoot": workspace_root}) or ()
    ]


def list_models(
    provider: str,
    api_key: str,
    base_url: str | None = None,
    openai_transport: OpenAiTransport | str = OpenAiTransport.CHAT_COMPLETIONS,
) -> list[AvailableModel]:
    """Models a provider offers (``provider`` such as ``openai``, ``anthropic``, ``openrouter``, ``ollama``)."""

    return [
        AvailableModel(item.get("id", ""), item.get("contextWindowTokens"))
        for item in host.invoke(
            "models.list",
            {
                "providerKind": provider,
                "baseUrl": base_url,
                "apiKey": api_key,
                "openAiTransport": _enum_value(openai_transport),
            },
        )
        or ()
    ]
