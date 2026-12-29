using StemCode.Domain.Models;

namespace StemCode.Domain.Abstractions;

public interface IAgentProviderProfileFactory
{
    AgentProviderProfile CreateOpenAi();

    AgentProviderProfile CreateOpenAiChatGptAccount();

    AgentProviderProfile CreateAnthropicClaudeAccount();

    AgentProviderProfile CreateGitHubCopilot();

    AgentProviderProfile CreateOpenRouter();

    AgentProviderProfile CreateTrustedRouter();

    AgentProviderProfile CreateKiloCode();

    AgentProviderProfile CreateOllama();

    AgentProviderProfile CreateLmStudio(string? baseUrl = null);

    AgentProviderProfile CreateOllamaCloud();

    AgentProviderProfile CreateCerebras();

    AgentProviderProfile CreateGroq();

    AgentProviderProfile CreateOpenCodeZen();

    AgentProviderProfile CreateDeepSeek();

    AgentProviderProfile CreateCompatible(string baseUrl);

    AgentProviderProfile CreateGoogleAiStudio();

    AgentProviderProfile CreateAnthropic();
}
