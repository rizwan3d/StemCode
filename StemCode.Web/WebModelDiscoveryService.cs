using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Sdk;

namespace StemCode.Web;

public sealed class WebModelDiscoveryService
{
    private readonly WebStateStore _store;
    private readonly IHttpClientFactory _httpClientFactory;

    public WebModelDiscoveryService(WebStateStore store, IHttpClientFactory httpClientFactory)
    {
        _store = store;
        _httpClientFactory = httpClientFactory;
    }

    public async Task<PublicSettings> RefreshAsync(CancellationToken cancellationToken)
    {
        (WebSettings settings, string apiKey) = await _store.GetSettingsAsync();
        if (!settings.OnboardingComplete)
            throw new InvalidOperationException("Complete provider setup first.");
        if (!Enum.TryParse(settings.Provider, true, out ProviderKind provider))
            throw new InvalidOperationException($"Unknown provider '{settings.Provider}'.");

        string credential = string.IsNullOrWhiteSpace(apiKey) && provider is ProviderKind.Ollama or ProviderKind.LmStudio
            ? "local"
            : apiKey;
        if (string.IsNullOrWhiteSpace(credential))
            throw new InvalidOperationException($"An API key is required for {provider.ToDisplayName()}.");

        string? baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl)
            ? provider.GetManagedBaseUrl()
            : settings.BaseUrl;
        AgentProviderProfile profile = new(provider, baseUrl, OpenAiTransport.ChatCompletions);
        StemCodeModelCatalog catalog = new(_httpClientFactory.CreateClient("StemCode.ModelDiscovery"));
        IReadOnlyList<AvailableModel> models = await catalog.GetAvailableModelsAsync(
            profile,
            credential,
            cancellationToken);

        return await _store.UpdateAvailableModelsAsync(
            settings.Provider,
            settings.Model,
            models.Select(model => model.Id));
    }
}
