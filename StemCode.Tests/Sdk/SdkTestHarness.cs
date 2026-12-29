using Microsoft.Extensions.DependencyInjection;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Sdk;

namespace StemCode.Tests.Sdk;

/// <summary>
/// Drives real SDK turns end to end without network access: model discovery
/// and the provider transport are replaced with deterministic fakes.
/// </summary>
internal static class SdkTestHarness
{
    public const string ModelId = "test-model";

    public static StemCodeClientBuilder CreateBuilder(FakeProviderClient provider, string? workspace = null)
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseOpenAiCompatible("http://localhost:1/v1", "sk-test", ModelId)
            .UseInMemoryStorage()
            .WithWorkspace(workspace ?? Path.GetTempPath())
            .ConfigureServices(services =>
            {
                services.AddSingleton<IModelDiscoveryService>(new FakeModelDiscoveryService());
                services.AddSingleton<IConversationProviderClient>(provider);
            });
        return builder;
    }

    private sealed class FakeModelDiscoveryService : IModelDiscoveryService
    {
        public Task<ModelDiscoveryResult> DiscoverAndSelectAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(new ModelDiscoveryResult(
                [new AvailableModel(ModelId)],
                ModelId,
                ModelSelectionSource.ConfiguredDefault,
                ConfiguredDefaultModelStatus.Matched,
                ModelId,
                HadDuplicateModelIds: false));
        }
    }
}

/// <summary>Returns scripted OpenAI chat-completion payloads and records every request.</summary>
internal sealed class FakeProviderClient : IConversationProviderClient
{
    private readonly Func<ConversationProviderRequest, string> _reply;
    private readonly List<ConversationProviderRequest> _requests = [];

    public FakeProviderClient(Func<ConversationProviderRequest, string>? reply = null)
    {
        _reply = reply ?? (request => "echo:" + LastUserText(request));
    }

    public IReadOnlyList<ConversationProviderRequest> Requests
    {
        get { lock (_requests) { return _requests.ToArray(); } }
    }

    public Task<ConversationProviderPayload> SendAsync(
        ConversationProviderRequest request,
        CancellationToken cancellationToken)
    {
        lock (_requests)
        {
            _requests.Add(request);
        }

        string text = _reply(request);
        string json = "{\"id\":\"r1\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":" +
            System.Text.Json.JsonSerializer.Serialize(text) + "}}]}";
        return Task.FromResult(new ConversationProviderPayload(request.ProviderProfile.ProviderKind, json, "r1"));
    }

    public static string LastUserText(ConversationProviderRequest request)
    {
        return request.Messages.LastOrDefault(message => message.Role == "user")?.Content ?? string.Empty;
    }
}
