using System.Text.Json;
using StemCode.Domain.Models;

namespace StemCode.Infrastructure.Conversation;

internal static class OpenAiTransportResolver
{
    public static OpenAiTransport Resolve(AgentProviderProfile profile, Uri baseUri, string modelId, JsonElement? catalog = null)
    {
        if (profile.ProviderKind is not (ProviderKind.OpenAi or ProviderKind.OpenAiCompatible))
            return OpenAiTransport.ChatCompletions;
        if (profile.OpenAiTransport != OpenAiTransport.Auto)
            return profile.OpenAiTransport;

        if (catalog is { ValueKind: JsonValueKind.Object } root)
        {
            OpenAiTransport? match = null;
            foreach (JsonProperty entry in root.EnumerateObject())
            {
                JsonElement provider = entry.Value;
                if (provider.ValueKind != JsonValueKind.Object ||
                    !provider.TryGetProperty("api", out JsonElement api) ||
                    api.ValueKind != JsonValueKind.String ||
                    !Uri.TryCreate(api.GetString(), UriKind.Absolute, out Uri? endpoint) ||
                    !string.Equals(endpoint.AbsoluteUri.TrimEnd('/'), baseUri.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal) ||
                    !provider.TryGetProperty("models", out JsonElement models) ||
                    models.ValueKind != JsonValueKind.Object ||
                    !models.TryGetProperty(modelId, out JsonElement model) ||
                    model.ValueKind != JsonValueKind.Object)
                    continue;

                JsonElement package;
                if (!(model.TryGetProperty("provider", out JsonElement metadata) &&
                      metadata.ValueKind == JsonValueKind.Object &&
                      metadata.TryGetProperty("npm", out package)) &&
                    !provider.TryGetProperty("npm", out package))
                    continue;
                if (package.ValueKind != JsonValueKind.String) continue;
                OpenAiTransport? candidate = package.GetString() switch
                {
                    "@ai-sdk/openai" => OpenAiTransport.Responses,
                    "@ai-sdk/openai-compatible" => OpenAiTransport.ChatCompletions,
                    _ => null
                };
                if (candidate is null) continue;
                if (match is not null && match != candidate) return Default(profile, baseUri);
                match = candidate;
            }
            if (match is not null) return match.Value;
        }
        return Default(profile, baseUri);
    }

    private static OpenAiTransport Default(AgentProviderProfile profile, Uri baseUri)
        => profile.ProviderKind == ProviderKind.OpenAi &&
           baseUri.Scheme == Uri.UriSchemeHttps &&
           string.Equals(baseUri.Host, "api.openai.com", StringComparison.OrdinalIgnoreCase) &&
           baseUri.IsDefaultPort
            ? OpenAiTransport.Responses : OpenAiTransport.ChatCompletions;
}
