using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Infrastructure.StemCodeEnterprise;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace StemCode.Infrastructure.Conversation;

internal sealed class OpenAiCompatibleConversationProviderAdapter : IConversationProviderAdapter
{
    private const string OpenRouterApplicationUrl = "https://github.com/rizwan3d/StemCode";
    private const string KiloCodeEditorName = "StemCode";
    private const string KiloCodeUserAgent = "stemcode-kilo-provider";

    private readonly IConversationProviderHttpExecutor _httpExecutor;
    private readonly ConversationProviderRequestPayloadFactory _payloadFactory;
    private readonly ConversationProviderResponseNormalizer _responseNormalizer;
    private readonly IStemCodeEnterpriseCredentialService? _stemCodeEnterpriseCredentialService;
    private readonly ProviderRequestProjectHeaderProvider? _providerRequestProjectHeaderProvider;

    public OpenAiCompatibleConversationProviderAdapter(
        IConversationProviderHttpExecutor httpExecutor,
        ConversationProviderRequestPayloadFactory payloadFactory,
        ConversationProviderResponseNormalizer? responseNormalizer = null,
        IStemCodeEnterpriseCredentialService? stemCodeEnterpriseCredentialService = null,
        ProviderRequestProjectHeaderProvider? providerRequestProjectHeaderProvider = null)
    {
        _httpExecutor = httpExecutor;
        _payloadFactory = payloadFactory;
        _responseNormalizer = responseNormalizer ?? new ConversationProviderResponseNormalizer();
        _stemCodeEnterpriseCredentialService = stemCodeEnterpriseCredentialService;
        _providerRequestProjectHeaderProvider = providerRequestProjectHeaderProvider;
    }

    public async Task<ConversationProviderPayload> SendAsync(
        ConversationProviderRequest request,
        CancellationToken cancellationToken)
    {
        bool useResponses = (request.ProviderProfile.ProviderKind is ProviderKind.OpenAi or ProviderKind.OpenAiCompatible) &&
            (request.ProviderProfile.OpenAiTransport == OpenAiTransport.Responses ||
             request.ProviderProfile.OpenAiTransport == OpenAiTransport.Auto && IsResponsesModel(request.ModelId));
        bool streamChat = !useResponses && (request.ProviderProfile.ProviderKind is ProviderKind.OpenAi or ProviderKind.OpenAiCompatible);
        string requestBody = useResponses
            ? JsonSerializer.Serialize(
                _payloadFactory.BuildResponsesRequest(request),
                OpenAiConversationJsonContext.Default.OpenAiResponsesRequest)
            : JsonSerializer.Serialize(
                _payloadFactory.BuildChatCompletionRequest(request) with { Stream = streamChat ? true : null },
                OpenAiConversationJsonContext.Default.OpenAiChatCompletionRequest);
        string path = useResponses ? "responses" : "chat/completions";
        Uri baseUri = request.ProviderProfile.ResolveBaseUri();
        string authorizationValue = request.ApiKey;
        bool usesStemCodeEnterpriseCredentials = _stemCodeEnterpriseCredentialService?.CanResolve(request.ApiKey) == true;

        if (usesStemCodeEnterpriseCredentials)
        {
            IStemCodeEnterpriseCredentialService enterpriseCredentialService =
                _stemCodeEnterpriseCredentialService ??
                throw new InvalidOperationException("StemCode Enterprise credentials cannot be resolved in this runtime.");

            StemCodeEnterpriseResolvedCredential credential = await enterpriseCredentialService.ResolveAsync(
                request.ApiKey,
                forceRefresh: false,
                cancellationToken);
            authorizationValue = credential.AccessToken;

            return await _httpExecutor.ExecuteAsync(
                request.ProviderProfile.ProviderKind,
                () => CreateHttpRequest(
                    baseUri,
                    path,
                    request.ProviderProfile.ProviderKind,
                    authorizationValue,
                    requestBody,
                    usesStemCodeEnterpriseCredentials),
                cancellationToken,
                refreshAuthorizationAsync: async token =>
                {
                    credential = await enterpriseCredentialService.ResolveAsync(
                        request.ApiKey,
                        forceRefresh: true,
                        token);
                    authorizationValue = credential.AccessToken;
                    return true;
                },
                normalizeResponseBody: useResponses ? _responseNormalizer.NormalizeOpenAiResponsesBody : null,
                onRetryAsync: request.OnProviderRetryAsync,
                readResponseBodyAsync: useResponses ? OpenAiResponsesEventStreamParser.ReadResponseBodyAsync : streamChat ? ChatCompletionEventStreamParser.ReadResponseBodyAsync : null,
                onAssistantMessageChunkAsync: useResponses || streamChat ? request.OnAssistantMessageChunkAsync : null);
        }

        return await _httpExecutor.ExecuteAsync(
            request.ProviderProfile.ProviderKind,
            () => CreateHttpRequest(
                baseUri,
                path,
                request.ProviderProfile.ProviderKind,
                authorizationValue,
                requestBody,
                usesStemCodeEnterpriseCredentials),
            cancellationToken,
            normalizeResponseBody: useResponses ? _responseNormalizer.NormalizeOpenAiResponsesBody : null,
            onRetryAsync: request.OnProviderRetryAsync,
            readResponseBodyAsync: useResponses ? OpenAiResponsesEventStreamParser.ReadResponseBodyAsync : streamChat ? ChatCompletionEventStreamParser.ReadResponseBodyAsync : null,
            onAssistantMessageChunkAsync: useResponses || streamChat ? request.OnAssistantMessageChunkAsync : null);
    }

    private static bool IsResponsesModel(string model)
    {
        string name = model.Split('/')[^1];
        return name.StartsWith("o3-pro", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("o3-deep-research", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("o4-mini-deep-research", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("-codex", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("gpt-5-pro", StringComparison.OrdinalIgnoreCase);
    }

    private HttpRequestMessage CreateHttpRequest(
        Uri baseUri,
        string path,
        ProviderKind providerKind,
        string apiKey,
        string requestBody,
        bool usesStemCodeEnterpriseCredentials)
    {
        HttpRequestMessage httpRequest = new(HttpMethod.Post, new Uri(baseUri, path));
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        string requestTitle =
            ProviderRequestProjectHeaderProvider.GetConfiguredTitle() ??
            ProviderRequestProjectHeaderProvider.DefaultRequestTitle;
        if (providerKind == ProviderKind.OpenRouter)
        {
            httpRequest.Headers.TryAddWithoutValidation("HTTP-Referer", OpenRouterApplicationUrl);
            httpRequest.Headers.TryAddWithoutValidation("X-Title", requestTitle);
        }
        else if (providerKind == ProviderKind.KiloCode)
        {
            httpRequest.Headers.TryAddWithoutValidation("X-KILOCODE-EDITORNAME", KiloCodeEditorName);
            httpRequest.Headers.TryAddWithoutValidation("User-Agent", KiloCodeUserAgent);
        }

        string? configuredProjectName = ProviderRequestProjectHeaderProvider.GetConfiguredProjectName();
        if (usesStemCodeEnterpriseCredentials)
        {
            httpRequest.Headers.TryAddWithoutValidation("X-Title", requestTitle);
        }

        if (usesStemCodeEnterpriseCredentials || configuredProjectName is not null)
        {
            httpRequest.Headers.TryAddWithoutValidation(
                "X-Project",
                _providerRequestProjectHeaderProvider?.GetProjectName() ??
                configuredProjectName ??
                ProviderRequestProjectHeaderProvider.ResolveProjectName(StemCode.Application.Abstractions.WorkspaceRootScope.CurrentOrProcessDirectory()));
        }

        httpRequest.Content = new StringContent(requestBody, Encoding.UTF8, "application/json");
        return httpRequest;
    }
}
