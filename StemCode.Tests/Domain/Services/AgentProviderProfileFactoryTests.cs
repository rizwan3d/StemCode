using FluentAssertions;
using StemCode.Domain.Models;
using StemCode.Domain.Services;

namespace StemCode.Tests.Domain.Services;

public sealed class AgentProviderProfileFactoryTests
{
    private readonly AgentProviderProfileFactory _sut = new();

    [Fact]
    public void CreateOpenAi_Should_ReturnOpenAiProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateOpenAi();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.OpenAi, null));
    }

    [Fact]
    public void CreateOpenAiChatGptAccount_Should_ReturnOpenAiChatGptAccountProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateOpenAiChatGptAccount();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.OpenAiChatGptAccount, null));
    }

    [Fact]
    public void CreateAnthropicClaudeAccount_Should_ReturnAnthropicClaudeAccountProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateAnthropicClaudeAccount();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.AnthropicClaudeAccount, null));
    }

    [Fact]
    public void CreateGitHubCopilot_Should_ReturnGitHubCopilotProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateGitHubCopilot();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.GitHubCopilot, null));
    }

    [Fact]
    public void CreateOpenRouter_Should_ReturnOpenRouterProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateOpenRouter();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.OpenRouter, null));
    }

    [Fact]
    public void CreateTrustedRouter_Should_ReturnTrustedRouterProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateTrustedRouter();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.TrustedRouter, null));
    }

    [Fact]
    public void CreateKiloCode_Should_ReturnKiloCodeProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateKiloCode();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.KiloCode, null));
    }

    [Fact]
    public void CreateOllama_Should_ReturnOllamaProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateOllama();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.Ollama, null));
    }

    [Fact]
    public void CreateLmStudio_Should_ReturnLmStudioProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateLmStudio();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.LmStudio, null));
    }

    [Fact]
    public void CreateLmStudio_Should_NormalizeCustomBaseUrl_When_BaseUrlIsProvided()
    {
        AgentProviderProfile profile = _sut.CreateLmStudio(" http://127.0.0.1:4321/ ");

        profile.Should().Be(new AgentProviderProfile(ProviderKind.LmStudio, "http://127.0.0.1:4321/v1"));
    }

    [Fact]
    public void CreateOllamaCloud_Should_ReturnOllamaCloudProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateOllamaCloud();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.OllamaCloud, null));
    }

    [Fact]
    public void CreateCerebras_Should_ReturnCerebrasProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateCerebras();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.Cerebras, null));
    }

    [Fact]
    public void CreateGroq_Should_ReturnGroqProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateGroq();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.Groq, null));
    }

    [Fact]
    public void CreateOpenCodeZen_Should_ReturnOpenCodeZenProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateOpenCodeZen();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.OpenCodeZen, null));
    }

    [Fact]
    public void CreateDeepSeek_Should_ReturnDeepSeekProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateDeepSeek();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.DeepSeek, null));
    }

    [Fact]
    public void CreateGoogleAiStudio_Should_ReturnGoogleAiStudioProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateGoogleAiStudio();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.GoogleAiStudio, null));
    }

    [Fact]
    public void CreateAnthropic_Should_ReturnAnthropicProfile_When_Called()
    {
        AgentProviderProfile profile = _sut.CreateAnthropic();

        profile.Should().Be(new AgentProviderProfile(ProviderKind.Anthropic, null));
    }

    [Fact]
    public void CreateCompatible_Should_NormalizeTrailingSlash_When_BaseUrlIsProvided()
    {
        AgentProviderProfile profile = _sut.CreateCompatible(" https://provider.example.com/v1/ ");

        profile.Should().Be(new AgentProviderProfile(ProviderKind.OpenAiCompatible, "https://provider.example.com/v1"));
    }

    [Fact]
    public void CreateCompatible_Should_AppendV1_When_RootBaseUrlIsProvided()
    {
        AgentProviderProfile profile = _sut.CreateCompatible(" http://127.0.0.1:1234 ");

        profile.Should().Be(new AgentProviderProfile(ProviderKind.OpenAiCompatible, "http://127.0.0.1:1234/v1"));
    }

    [Fact]
    public void CreateCompatible_Should_ThrowArgumentException_When_BaseUrlIsWhitespace()
    {
        Action act = () => _sut.CreateCompatible("  ");

        act.Should().Throw<ArgumentException>();
    }
}
