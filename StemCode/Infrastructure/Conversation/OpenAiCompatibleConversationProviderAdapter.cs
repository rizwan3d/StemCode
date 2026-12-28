using StemCode.Application.Models;
using StemCode.Application.Exceptions;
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
        if (request.ProviderProfile.OpenAiTransport != OpenAiTransport.Auto ||
            request.ProviderProfile.ProviderKind is not (ProviderKind.OpenAi or ProviderKind.OpenAiCompatible))
            return await SendTransportAsync(request, request.ProviderProfile.OpenAiTransport == OpenAiTransport.Responses &&
                request.ProviderProfile.ProviderKind is (ProviderKind.OpenAi or ProviderKind.OpenAiCompatible), cancellationToken);

        Uri baseUri = request.ProviderProfile.ResolveBaseUri();
        string key = OpenAiTransportCapabilityCache.Key(request.ProviderProfile.ProviderKind, baseUri, request.ModelId);
        OpenAiTransport? cached = OpenAiTransportCapabilityCache.Get(key);
        JsonElement? catalog = cached is null ? await OpenAiTransportCatalog.GetAsync(cancellationToken) : null;
        OpenAiTransport transport = cached ?? OpenAiTransportResolver.Resolve(request.ProviderProfile, baseUri, request.ModelId, catalog);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var result = await SendTransportAsync(request, transport == OpenAiTransport.Responses, cancellationToken);
                OpenAiTransportCapabilityCache.Set(key, transport);
                return result with { RetryCount = result.RetryCount + attempt };
            }
            catch (ConversationProviderException ex) when (ex.Data["TransportEndpointUnsupported"] is true)
            {
                OpenAiTransportCapabilityCache.Remove(key);
                if (attempt != 0)
                    throw new ConversationProviderException("Neither API endpoint was accepted. Select Responses or Chat Completions manually in provider settings. Verify the base URL and model in your provider documentation, or run /provider transport.", ex) { RequiresTransportSelection = true };
                transport = transport == OpenAiTransport.Responses ? OpenAiTransport.ChatCompletions : OpenAiTransport.Responses;
                if (request.OnProviderRetryAsync is not null)
                    await request.OnProviderRetryAsync(new ProviderRetryProgress(1, 1, $"Trying {transport} API after endpoint rejection"), cancellationToken);
            }
        }
    }

    private async Task<ConversationProviderPayload> SendTransportAsync(
        ConversationProviderRequest request, bool useResponses, CancellationToken cancellationToken)
    {
        bool streamChat = !useResponses && (request.ProviderProfile.ProviderKind is ProviderKind.OpenAi or ProviderKind.OpenAiCompatible);
        try
        {
            return await SendRequestAsync(request, useResponses, streamChat, cancellationToken);
        }
        catch (ConversationProviderException ex) when (streamChat && ex.Data["StreamingUnsupported"] is true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.OnProviderRetryAsync is not null)
                await request.OnProviderRetryAsync(new ProviderRetryProgress(1, 1, "Provider rejected streaming. Retrying without streaming."), cancellationToken);

            var result = await SendRequestAsync(request, useResponses: false, streamChat: false, cancellationToken);
            return result with { RetryCount = result.RetryCount + 1 };
        }
    }

    private async Task<ConversationProviderPayload> SendRequestAsync(
        ConversationProviderRequest request, bool useResponses, bool streamChat, CancellationToken cancellationToken)
    {
        Uri baseUri = request.ProviderProfile.ResolveBaseUri();
        string requestBody = useResponses
            ? JsonSerializer.Serialize(
                _payloadFactory.BuildResponsesRequest(request),
                OpenAiConversationJsonContext.Default.OpenAiResponsesRequest)
            : JsonSerializer.Serialize(
                _payloadFactory.BuildChatCompletionRequest(request) with { Stream = streamChat ? true : null },
                OpenAiConversationJsonContext.Default.OpenAiChatCompletionRequest);
        string path = useResponses ? "responses" : "chat/completions";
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
        if (providerKind is ProviderKind.OpenRouter or ProviderKind.TrustedRouter)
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
