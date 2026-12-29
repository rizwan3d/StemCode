using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Domain.Models;
using AiReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort;

namespace StemCode.Sdk.Internal;

/// <summary>
/// Sends StemCode provider requests through a Microsoft.Extensions.AI
/// <see cref="IChatClient"/>. Responses are written back in the chat-completions
/// shape the existing response mapper reads, so the rest of the agent loop
/// (tool calls, reasoning, usage) is unchanged.
/// </summary>
internal sealed class ChatClientConversationProviderClient : IConversationProviderClient
{
    private readonly IChatClient _chatClient;

    public ChatClientConversationProviderClient(IChatClient chatClient)
    {
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
    }

    public async Task<ConversationProviderPayload> SendAsync(
        ConversationProviderRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        List<ChatMessage> messages = CreateMessages(request);
        ChatOptions options = CreateOptions(request);

        ChatResponse response;
        bool streamed = false;
        if (request.OnAssistantMessageChunkAsync is { } onChunk)
        {
            List<ChatResponseUpdate> updates = [];
            await foreach (ChatResponseUpdate update in _chatClient
                .GetStreamingResponseAsync(messages, options, cancellationToken)
                .ConfigureAwait(false))
            {
                updates.Add(update);
                string text = update.Text;
                if (!string.IsNullOrEmpty(text))
                {
                    streamed = true;
                    await onChunk(text, cancellationToken).ConfigureAwait(false);
                }
            }

            response = updates.ToChatResponse();
        }
        else
        {
            response = await _chatClient.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }

        string responseId = response.ResponseId ?? "chatclient-" + Guid.NewGuid().ToString("N");
        ProviderKind providerKind = request.ProviderProfile.ProviderKind == ProviderKind.OpenAiChatGptAccount
            ? ProviderKind.OpenAiCompatible
            : request.ProviderProfile.ProviderKind;
        return new ConversationProviderPayload(
            providerKind,
            WriteChatCompletion(response, responseId),
            responseId,
            AssistantMessageWasStreamed: streamed);
    }

    internal static List<ChatMessage> CreateMessages(ConversationProviderRequest request)
    {
        List<ChatMessage> messages = [];
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new ChatMessage(ChatRole.System, request.SystemPrompt));
        }

        foreach (ConversationRequestMessage message in request.Messages)
        {
            switch (message.Role)
            {
                case "user":
                    messages.Add(new ChatMessage(ChatRole.User, CreateUserContents(message)));
                    break;

                case "assistant":
                    List<AIContent> assistantContents = [];
                    if (!string.IsNullOrWhiteSpace(message.ReasoningContent))
                    {
                        assistantContents.Add(new TextReasoningContent(message.ReasoningContent));
                    }

                    if (!string.IsNullOrEmpty(message.Content))
                    {
                        assistantContents.Add(new TextContent(message.Content));
                    }

                    foreach (ConversationToolCall toolCall in message.ToolCalls)
                    {
                        assistantContents.Add(new FunctionCallContent(
                            toolCall.Id,
                            toolCall.Name,
                            ParseArguments(toolCall.ArgumentsJson)));
                    }

                    messages.Add(new ChatMessage(ChatRole.Assistant, assistantContents));
                    break;

                case "tool":
                    messages.Add(new ChatMessage(
                        ChatRole.Tool,
                        [new FunctionResultContent(message.ToolCallId!, message.Content)]));
                    break;

                default:
                    messages.Add(new ChatMessage(new ChatRole(message.Role), message.Content));
                    break;
            }
        }

        return messages;
    }

    private static List<AIContent> CreateUserContents(ConversationRequestMessage message)
    {
        List<AIContent> contents = [];
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            contents.Add(new TextContent(message.Content));
        }

        foreach (ConversationAttachment attachment in message.Attachments)
        {
            if (attachment.IsText)
            {
                contents.Add(new TextContent($"Attachment {attachment.Name}:\n{attachment.TextContent}"));
            }
            else if (!string.IsNullOrWhiteSpace(attachment.ContentBase64))
            {
                contents.Add(new DataContent(Convert.FromBase64String(attachment.ContentBase64), attachment.MediaType)
                {
                    Name = attachment.Name
                });
            }
        }

        return contents;
    }

    private static ChatOptions CreateOptions(ConversationProviderRequest request)
    {
        ChatOptions options = new() { ModelId = request.ModelId };
        if (request.AvailableTools.Count > 0)
        {
            options.Tools = [.. request.AvailableTools.Select(static tool =>
                (AITool)AIFunctionFactory.CreateDeclaration(tool.Name, tool.Description, tool.Schema))];
            options.ToolMode = ChatToolMode.Auto;
        }

        if (MapReasoningEffort(request.ReasoningEffort) is { } effort)
        {
            options.Reasoning = new Microsoft.Extensions.AI.ReasoningOptions { Effort = effort };
        }

        return options;
    }

    private static AiReasoningEffort? MapReasoningEffort(string? reasoningEffort)
    {
        return reasoningEffort switch
        {
            ReasoningEffortOptions.None => AiReasoningEffort.None,
            ReasoningEffortOptions.Minimal or ReasoningEffortOptions.Low => AiReasoningEffort.Low,
            ReasoningEffortOptions.Medium => AiReasoningEffort.Medium,
            ReasoningEffortOptions.High => AiReasoningEffort.High,
            ReasoningEffortOptions.XHigh or ReasoningEffortOptions.Max => AiReasoningEffort.ExtraHigh,
            _ => null
        };
    }

    internal static Dictionary<string, object?> ParseArguments(string argumentsJson)
    {
        Dictionary<string, object?> arguments = new(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return arguments;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                {
                    arguments[property.Name] = property.Value.Clone();
                }
            }
        }
        catch (JsonException)
        {
            // Keep the call; the model sees empty arguments rather than a transport failure.
        }

        return arguments;
    }

    internal static string WriteChatCompletion(ChatResponse response, string responseId)
    {
        StringBuilder text = new();
        StringBuilder reasoning = new();
        List<FunctionCallContent> calls = [];
        foreach (ChatMessage message in response.Messages)
        {
            foreach (AIContent content in message.Contents)
            {
                switch (content)
                {
                    case TextContent textContent:
                        text.Append(textContent.Text);
                        break;
                    case TextReasoningContent reasoningContent:
                        reasoning.Append(reasoningContent.Text);
                        break;
                    case FunctionCallContent call:
                        calls.Add(call);
                        break;
                }
            }
        }

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", responseId);
            writer.WriteStartArray("choices");
            writer.WriteStartObject();
            writer.WriteNumber("index", 0);
            writer.WriteString("finish_reason", calls.Count > 0 ? "tool_calls" : "stop");
            writer.WriteStartObject("message");
            writer.WriteString("role", "assistant");
            if (text.Length > 0)
            {
                writer.WriteString("content", text.ToString());
            }
            else
            {
                writer.WriteNull("content");
            }

            if (reasoning.Length > 0)
            {
                writer.WriteString("reasoning_content", reasoning.ToString());
            }

            if (calls.Count > 0)
            {
                writer.WriteStartArray("tool_calls");
                int ordinal = 0;
                foreach (FunctionCallContent call in calls)
                {
                    writer.WriteStartObject();
                    writer.WriteString(
                        "id",
                        string.IsNullOrWhiteSpace(call.CallId) ? $"{responseId}_call_{++ordinal}" : call.CallId);
                    writer.WriteString("type", "function");
                    writer.WriteStartObject("function");
                    writer.WriteString("name", call.Name);
                    writer.WriteString("arguments", SerializeArguments(call.Arguments));
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();

            if (response.Usage is { } usage)
            {
                writer.WriteStartObject("usage");
                WriteOptionalNumber(writer, "prompt_tokens", usage.InputTokenCount);
                WriteOptionalNumber(writer, "completion_tokens", usage.OutputTokenCount);
                WriteOptionalNumber(writer, "total_tokens", usage.TotalTokenCount);
                if (usage.CachedInputTokenCount is { } cached)
                {
                    writer.WriteStartObject("prompt_tokens_details");
                    writer.WriteNumber("cached_tokens", cached);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static string SerializeArguments(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "{}";
        }

        return JsonSerializer.Serialize(
            arguments,
            AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IDictionary<string, object?>)));
    }

    private static void WriteOptionalNumber(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is { } number)
        {
            writer.WriteNumber(name, number);
        }
    }
}

/// <summary>Reports the chat client's model as the only available model, without network discovery.</summary>
internal sealed class ChatClientModelDiscoveryService(string modelId) : IModelDiscoveryService
{
    public Task<ModelDiscoveryResult> DiscoverAndSelectAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(new ModelDiscoveryResult(
            [new AvailableModel(modelId)],
            modelId,
            ModelSelectionSource.ConfiguredDefault,
            ConfiguredDefaultModelStatus.Matched,
            modelId,
            HadDuplicateModelIds: false));
    }
}
