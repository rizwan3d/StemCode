using Microsoft.Extensions.Logging.Abstractions;
using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Infrastructure.Models;

namespace StemCode.Sdk;

/// <summary>
/// Reads the model catalog exposed by a configured provider without creating an
/// agent session.
/// </summary>
public sealed class StemCodeModelCatalog
{
    private readonly OpenAiCompatibleModelProviderClient _client;

    public StemCodeModelCatalog(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _client = new OpenAiCompatibleModelProviderClient(
            httpClient,
            NullLogger<OpenAiCompatibleModelProviderClient>.Instance);
    }

    public Task<IReadOnlyList<AvailableModel>> GetAvailableModelsAsync(
        AgentProviderProfile providerProfile,
        string apiKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(providerProfile);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        return _client.GetAvailableModelsAsync(providerProfile, apiKey, cancellationToken);
    }
}
