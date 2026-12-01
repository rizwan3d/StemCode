using StemCode.Application.Models;

namespace StemCode.Application.Abstractions;

/// <summary>
/// Transforms the final provider request immediately before it is logged and
/// sent. Implementations must not return <see langword="null"/>.
/// </summary>
public interface IConversationRequestTransformer
{
    ConversationProviderRequest Transform(ConversationProviderRequest request);
}
