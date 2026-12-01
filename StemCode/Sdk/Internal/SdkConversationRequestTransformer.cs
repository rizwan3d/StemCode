using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Domain.Models;

namespace StemCode.Sdk.Internal;

internal sealed class SdkConversationRequestTransformer : IConversationRequestTransformer
{
    private readonly IReadOnlyList<Func<ConversationProviderRequest, ConversationProviderRequest>> _transforms;
    private readonly IReadOnlyList<Action<PreparedRequestMetadata>> _diagnostics;

    public SdkConversationRequestTransformer(
        IReadOnlyList<Func<ConversationProviderRequest, ConversationProviderRequest>> transforms,
        IReadOnlyList<Action<PreparedRequestMetadata>> diagnostics)
    {
        _transforms = transforms;
        _diagnostics = diagnostics;
    }

    public ConversationProviderRequest Transform(ConversationProviderRequest request)
    {
        foreach (Func<ConversationProviderRequest, ConversationProviderRequest> transform in _transforms)
        {
            request = transform(request)
                ?? throw new InvalidOperationException("An SDK request transform returned null.");
        }

        PreparedRequestMetadata metadata = new(
            request.ProviderProfile.ProviderKind.ToString(),
            ResolveEndpoint(request),
            request.ModelId,
            request.AvailableTools.Count,
            request.ReasoningEffort,
            request.ThinkingMode,
            request.ProviderProfile.OpenAiTransport);
        foreach (Action<PreparedRequestMetadata> diagnostic in _diagnostics)
        {
            diagnostic(metadata);
        }

        return request;
    }

    private static string? ResolveEndpoint(ConversationProviderRequest request)
    {
        try
        {
            return request.ProviderProfile.ResolveBaseUrl();
        }
        catch (InvalidOperationException)
        {
            return request.ProviderProfile.BaseUrl;
        }
    }
}
