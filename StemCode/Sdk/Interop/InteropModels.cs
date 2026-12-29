using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using StemCode.Application.Backend;
using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Sdk.Internal;

namespace StemCode.Sdk.Interop;

/// <summary>Converts SDK models to and from the JSON shapes the language bindings use.</summary>
internal static class InteropModels
{
    // --- Client results --------------------------------------------------

    public static JsonObject Session(StemCodeSession session)
    {
        return new JsonObject
        {
            ["sessionId"] = session.SessionId,
            ["providerName"] = session.ProviderName,
            ["modelId"] = session.ModelId,
            ["agentProfileName"] = session.AgentProfileName,
            ["thinkingMode"] = session.ThinkingMode,
            ["reasoningEffort"] = session.ReasoningEffort,
            ["showThinking"] = session.ShowThinking,
            ["sectionTitle"] = session.SectionTitle,
            ["isResumedSection"] = session.IsResumedSection,
            ["availableModelIds"] = InteropJson.Array(session.AvailableModelIds),
            ["conversationHistory"] = InteropJson.Array(session.ConversationHistory.Select(static message => (JsonNode?)new JsonObject
            {
                ["role"] = message.Role,
                ["content"] = message.Content,
                ["reasoningContent"] = message.ReasoningContent,
                ["reasoningDetailsJson"] = message.ReasoningDetailsJson
            }))
        };
    }

    public static JsonObject TurnResult(ConversationTurnResult result)
    {
        return new JsonObject
        {
            ["kind"] = InteropJson.EnumName(result.Kind),
            ["responseText"] = result.ResponseText,
            ["reasoningText"] = result.ReasoningText,
            ["toolExecutionResult"] = result.ToolExecutionResult is null ? null : ToolBatch(result.ToolExecutionResult),
            ["metrics"] = result.Metrics is null ? null : new JsonObject
            {
                ["inputTokens"] = result.Metrics.EstimatedInputTokens,
                ["outputTokens"] = result.Metrics.EstimatedOutputTokens,
                ["cachedInputTokens"] = result.Metrics.CachedInputTokens,
                ["elapsedMs"] = result.Metrics.Elapsed.TotalMilliseconds
            }
        };
    }

    public static JsonObject CommandResult(BackendCommandResult result)
    {
        return new JsonObject
        {
            ["command"] = new JsonObject
            {
                ["exitRequested"] = result.CommandResult.ExitRequested,
                ["message"] = result.CommandResult.Message,
                ["feedbackKind"] = InteropJson.EnumName(result.CommandResult.FeedbackKind),
                ["replaySession"] = result.CommandResult.ReplaySession
            },
            ["session"] = Session(StemCodeSession.FromBackend(result.SessionInfo))
        };
    }

    public static JsonObject ToolBatch(ToolExecutionBatchResult batch)
    {
        return new JsonObject
        {
            ["hasFailures"] = batch.HasFailures,
            ["displayText"] = batch.ToDisplayText(),
            ["results"] = InteropJson.Array(batch.Results.Select(static result => (JsonNode?)ToolInvocation(result)))
        };
    }

    public static JsonObject ToolCall(ConversationToolCall toolCall)
    {
        return new JsonObject
        {
            ["id"] = toolCall.Id,
            ["name"] = toolCall.Name,
            ["argumentsJson"] = toolCall.ArgumentsJson
        };
    }

    public static ConversationToolCall ToolCallFromJson(JsonNode? node, ConversationToolCall? baseline = null)
    {
        return new ConversationToolCall(
            InteropJson.Str(node, "id") ?? baseline?.Id ?? "call_" + Guid.NewGuid().ToString("N")[..8],
            InteropJson.Str(node, "name") ?? baseline?.Name ?? throw new ArgumentException("A tool call needs a name."),
            InteropJson.Str(node, "argumentsJson") ?? baseline?.ArgumentsJson ?? "{}");
    }

    public static JsonObject ToolInvocation(ToolInvocationResult result)
    {
        return new JsonObject
        {
            ["toolCallId"] = result.ToolCallId,
            ["toolName"] = result.ToolName,
            ["toolNameRecognized"] = result.ToolNameRecognized,
            ["status"] = InteropJson.EnumName(result.Result.Status),
            ["isSuccess"] = result.Result.IsSuccess,
            ["message"] = result.Result.Message,
            ["jsonResult"] = result.Result.JsonResult
        };
    }

    public static ToolResult ToolResultFromJson(JsonNode? node)
    {
        ToolResultStatus status = InteropJson.ParseEnum(InteropJson.Str(node, "status"), ToolResultStatus.Success);
        string message = InteropJson.Str(node, "message") is { Length: > 0 } text ? text : "Tool completed.";
        string json = InteropJson.Str(node, "jsonResult") is { Length: > 0 } raw ? raw : "{}";
        return new ToolResult(status, message, json);
    }

    public static ToolInvocationResult ToolInvocationFromJson(JsonNode? node, ConversationToolCall toolCall)
    {
        return new ToolInvocationResult(
            InteropJson.Str(node, "toolCallId") ?? toolCall.Id,
            InteropJson.Str(node, "toolName") ?? toolCall.Name,
            ToolResultFromJson(node),
            InteropJson.Bool(node, "toolNameRecognized", fallback: true));
    }

    public static IReadOnlyList<ConversationAttachment> Attachments(JsonNode? node, string name = "attachments")
    {
        return InteropJson.Arr(node, name)?
            .Select(static item => new ConversationAttachment(
                InteropJson.RequiredStr(item, "name"),
                InteropJson.RequiredStr(item, "mediaType"),
                InteropJson.Str(item, "contentBase64") is { Length: > 0 } data
                    ? data
                    : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(InteropJson.Str(item, "textContent") ?? string.Empty)),
                InteropJson.Str(item, "textContent")))
            .ToArray() ?? [];
    }

    public static JsonArray AttachmentsToJson(IEnumerable<ConversationAttachment> attachments)
    {
        return InteropJson.Array(attachments.Select(static attachment => (JsonNode?)new JsonObject
        {
            ["name"] = attachment.Name,
            ["mediaType"] = attachment.MediaType,
            ["contentBase64"] = attachment.ContentBase64,
            ["textContent"] = attachment.TextContent
        }));
    }

    // --- Agent requests and responses ------------------------------------

    public static JsonObject Request(StemRequest request)
    {
        StemRunOptions? options = request.Options;
        return new JsonObject
        {
            ["prompt"] = request.Prompt,
            ["attachments"] = AttachmentsToJson(request.Attachments),
            ["options"] = options is null ? null : new JsonObject
            {
                ["modelId"] = options.ModelId,
                ["reasoningEffort"] = options.ReasoningEffort is { } effort ? ReasoningEffortName(effort) : null,
                ["thinkingEnabled"] = options.ThinkingEnabled,
                ["additionalInstructions"] = options.AdditionalInstructions,
                ["responseSchema"] = options.ResponseSchema is null ? null : TryParse(options.ResponseSchema),
                ["maxStructuredOutputAttempts"] = options.MaxStructuredOutputAttempts,
                ["properties"] = Properties(options.Properties)
            }
        };
    }

    /// <summary>
    /// Builds a request from JSON. Values the JSON leaves out keep the
    /// <paramref name="baseline"/> values, so callbacks that only rewrite the
    /// prompt do not lose attachments or streaming callbacks.
    /// </summary>
    public static StemRequest RequestFromJson(JsonNode? node, StemRequest? baseline = null, Action<string>? onAssistantText = null)
    {
        if (node is JsonValue text && text.GetValueKind() == JsonValueKind.String)
        {
            return baseline is null
                ? new StemRequest(text.GetValue<string>()) { Options = onAssistantText is null ? null : new StemRunOptions { OnAssistantText = onAssistantText } }
                : baseline with { Prompt = text.GetValue<string>() };
        }

        string prompt = InteropJson.Str(node, "prompt") ?? baseline?.Prompt
            ?? throw new ArgumentException("A request needs a prompt.");

        StemRequest request = new(prompt)
        {
            Attachments = InteropJson.Has(node, "attachments") ? Attachments(node) : baseline?.Attachments ?? [],
            Options = baseline?.Options
        };

        JsonObject? options = InteropJson.Obj(node, "options");
        if (options is not null)
        {
            StemRunOptions current = baseline?.Options ?? new StemRunOptions();
            request = request with
            {
                Options = current with
                {
                    ModelId = InteropJson.Has(options, "modelId") ? InteropJson.Str(options, "modelId") : current.ModelId,
                    ReasoningEffort = InteropJson.Has(options, "reasoningEffort")
                        ? ParseReasoningEffort(InteropJson.Str(options, "reasoningEffort"))
                        : current.ReasoningEffort,
                    ThinkingEnabled = InteropJson.Has(options, "thinkingEnabled")
                        ? InteropJson.OptionalBool(options, "thinkingEnabled")
                        : current.ThinkingEnabled,
                    AdditionalInstructions = InteropJson.Has(options, "additionalInstructions")
                        ? InteropJson.Str(options, "additionalInstructions")
                        : current.AdditionalInstructions,
                    ResponseSchema = InteropJson.Has(options, "responseSchema")
                        ? InteropJson.SchemaText(options, "responseSchema")
                        : current.ResponseSchema,
                    MaxStructuredOutputAttempts = InteropJson.Int(options, "maxStructuredOutputAttempts")
                        ?? current.MaxStructuredOutputAttempts,
                    Properties = InteropJson.Has(options, "properties")
                        ? ReadProperties(InteropJson.Obj(options, "properties"))
                        : current.Properties
                }
            };
        }

        if (onAssistantText is not null)
        {
            Action<string>? previous = request.Options?.OnAssistantText;
            request = request with
            {
                Options = (request.Options ?? new StemRunOptions()) with
                {
                    OnAssistantText = previous is null ? onAssistantText : chunk => { previous(chunk); onAssistantText(chunk); }
                }
            };
        }

        return request;
    }

    public static JsonObject Response(StemResponse response)
    {
        return new JsonObject
        {
            ["text"] = response.Text,
            ["reasoning"] = response.Reasoning,
            ["agentId"] = response.AgentId,
            ["sessionId"] = response.SessionId,
            ["usage"] = response.Usage is null ? null : new JsonObject
            {
                ["inputTokens"] = response.Usage.InputTokens,
                ["outputTokens"] = response.Usage.OutputTokens,
                ["cachedInputTokens"] = response.Usage.CachedInputTokens,
                ["totalTokens"] = response.Usage.TotalTokens,
                ["elapsedMs"] = response.Usage.Elapsed.TotalMilliseconds
            },
            ["turnResult"] = response.TurnResult is null ? null : TurnResult(response.TurnResult),
            ["properties"] = Properties(response.Properties)
        };
    }

    /// <summary>
    /// Builds a response from JSON (or plain text). Fields the JSON leaves out
    /// keep the <paramref name="baseline"/> values, including the turn result.
    /// </summary>
    public static StemResponse ResponseFromJson(JsonNode? node, StemResponse? baseline = null)
    {
        if (node is null)
        {
            return baseline ?? throw new InvalidOperationException("The callback returned no response.");
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            string text = value.GetValue<string>();
            return baseline is null ? new StemResponse(text) : baseline with { Text = text };
        }

        JsonObject? usage = InteropJson.Obj(node, "usage");
        return new StemResponse(InteropJson.Str(node, "text") ?? baseline?.Text ?? string.Empty)
        {
            Reasoning = InteropJson.Has(node, "reasoning") ? InteropJson.Str(node, "reasoning") : baseline?.Reasoning,
            AgentId = InteropJson.Str(node, "agentId") ?? baseline?.AgentId,
            SessionId = InteropJson.Str(node, "sessionId") ?? baseline?.SessionId,
            Usage = usage is null
                ? InteropJson.Has(node, "usage") ? null : baseline?.Usage
                : new StemUsage(
                    InteropJson.Int(usage, "inputTokens") ?? 0,
                    InteropJson.Int(usage, "outputTokens") ?? 0,
                    InteropJson.Int(usage, "cachedInputTokens") ?? 0,
                    TimeSpan.FromMilliseconds(InteropJson.Int(usage, "elapsedMs") ?? 0)),
            TurnResult = baseline?.TurnResult,
            Properties = InteropJson.Has(node, "properties")
                ? ReadProperties(InteropJson.Obj(node, "properties")) ?? new Dictionary<string, object?>()
                : baseline?.Properties ?? new Dictionary<string, object?>()
        };
    }

    public static JsonObject? Properties(IEnumerable<KeyValuePair<string, object?>>? properties)
    {
        if (properties is null)
        {
            return null;
        }

        JsonObject obj = [];
        foreach ((string key, object? value) in properties)
        {
            obj[key] = InteropJson.ToNode(value);
        }

        return obj;
    }

    public static Dictionary<string, object?>? ReadProperties(JsonObject? node)
    {
        if (node is null)
        {
            return null;
        }

        Dictionary<string, object?> properties = new(StringComparer.Ordinal);
        foreach ((string key, JsonNode? value) in node)
        {
            properties[key] = value is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String
                ? scalar.GetValue<string>()
                : value?.DeepClone();
        }

        return properties;
    }

    public static ReasoningEffort? ParseReasoningEffort(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : InteropJson.ParseEnum(value, ReasoningEffort.Medium);
    }

    public static string ReasoningEffortName(ReasoningEffort effort) => ReasoningEffortNames.ToOption(effort);

    // --- Provider requests and payloads (model middleware, ConfigureRequest) ---

    public static JsonObject ProviderRequest(ConversationProviderRequest request)
    {
        return new JsonObject
        {
            ["provider"] = InteropJson.EnumName(request.ProviderProfile.ProviderKind),
            ["baseUrl"] = request.ProviderProfile.BaseUrl,
            ["modelId"] = request.ModelId,
            ["systemPrompt"] = request.SystemPrompt,
            ["reasoningEffort"] = request.ReasoningEffort,
            ["thinkingMode"] = request.ThinkingMode,
            ["showThinking"] = request.ShowThinking,
            ["messages"] = InteropJson.Array(request.Messages.Select(static message => (JsonNode?)new JsonObject
            {
                ["role"] = message.Role,
                ["content"] = message.Content,
                ["toolCallId"] = message.ToolCallId,
                ["toolCalls"] = InteropJson.Array(message.ToolCalls.Select(static call => (JsonNode?)ToolCall(call))),
                ["reasoningContent"] = message.ReasoningContent,
                ["attachments"] = AttachmentsToJson(message.Attachments)
            })),
            ["tools"] = InteropJson.Array(request.AvailableTools.Select(static tool => (JsonNode?)new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["schema"] = JsonNode.Parse(tool.Schema.GetRawText())
            }))
        };
    }

    /// <summary>Applies the fields present in <paramref name="node"/> to a provider request.</summary>
    public static ConversationProviderRequest ApplyProviderRequest(JsonNode? node, ConversationProviderRequest request)
    {
        if (node is not JsonObject obj)
        {
            return request;
        }

        ConversationProviderRequest updated = request with
        {
            ModelId = InteropJson.Str(obj, "modelId") ?? request.ModelId,
            SystemPrompt = InteropJson.Has(obj, "systemPrompt") ? InteropJson.Str(obj, "systemPrompt") : request.SystemPrompt,
            ReasoningEffort = InteropJson.Has(obj, "reasoningEffort") ? InteropJson.Str(obj, "reasoningEffort") : request.ReasoningEffort,
            ThinkingMode = InteropJson.Has(obj, "thinkingMode") ? InteropJson.Str(obj, "thinkingMode") : request.ThinkingMode,
            ShowThinking = InteropJson.OptionalBool(obj, "showThinking") ?? request.ShowThinking
        };

        if (InteropJson.Arr(obj, "messages") is { } messages)
        {
            updated = updated with { Messages = [.. messages.Select(MessageFromJson)] };
        }

        if (InteropJson.Arr(obj, "tools") is { } tools)
        {
            updated = updated with
            {
                AvailableTools = [.. tools.Select(static tool => new ToolDefinition(
                    InteropJson.RequiredStr(tool, "name"),
                    InteropJson.Str(tool, "description") ?? InteropJson.RequiredStr(tool, "name"),
                    JsonElementOf(tool?["schema"]) ?? JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}").RootElement.Clone()))]
            };
        }

        return updated;
    }

    private static ConversationRequestMessage MessageFromJson(JsonNode? node)
    {
        string role = InteropJson.Str(node, "role") ?? "user";
        string? content = InteropJson.Str(node, "content");
        return role switch
        {
            "assistant" when InteropJson.Arr(node, "toolCalls") is { Count: > 0 } calls => ConversationRequestMessage.AssistantToolCalls(
                [.. calls.Select(static call => ToolCallFromJson(call))],
                content,
                InteropJson.Str(node, "reasoningContent")),
            "assistant" => ConversationRequestMessage.AssistantMessage(content ?? string.Empty, InteropJson.Str(node, "reasoningContent")),
            "tool" => ConversationRequestMessage.ToolResult(InteropJson.RequiredStr(node, "toolCallId"), content ?? string.Empty),
            _ => ConversationRequestMessage.User(content ?? string.Empty, Attachments(node))
        };
    }

    public static JsonObject Payload(ConversationProviderPayload payload, StemModelCallContext? context)
    {
        JsonObject obj = new()
        {
            ["provider"] = InteropJson.EnumName(payload.ProviderKind),
            ["rawContent"] = payload.RawContent,
            ["responseId"] = payload.ResponseId,
            ["retryCount"] = payload.RetryCount,
            ["assistantMessageWasStreamed"] = payload.AssistantMessageWasStreamed
        };

        if (context is not null)
        {
            try
            {
                ConversationResponse parsed = context.ParseResponse(payload);
                obj["text"] = parsed.AssistantMessage;
                obj["reasoning"] = parsed.ReasoningContent;
                obj["toolCalls"] = InteropJson.Array(parsed.ToolCalls.Select(static call => (JsonNode?)ToolCall(call)));
                obj["usage"] = new JsonObject
                {
                    ["promptTokens"] = parsed.PromptTokens,
                    ["completionTokens"] = parsed.CompletionTokens,
                    ["totalTokens"] = parsed.TotalTokens,
                    ["cachedPromptTokens"] = parsed.CachedPromptTokens
                };
            }
            catch (Exception)
            {
                // The raw content is still available when a payload cannot be parsed.
            }
        }

        return obj;
    }

    /// <summary>
    /// Builds a provider payload from JSON. With <c>rawContent</c> the payload is
    /// used as is; otherwise <c>text</c>, <c>toolCalls</c> and <c>reasoning</c> are
    /// turned into a chat completion the response mapper understands.
    /// </summary>
    public static ConversationProviderPayload PayloadFromJson(
        JsonNode? node,
        ConversationProviderRequest request,
        ConversationProviderPayload? baseline)
    {
        if (node is null)
        {
            return baseline ?? throw new InvalidOperationException("Model middleware returned no payload.");
        }

        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            node = new JsonObject { ["text"] = value.GetValue<string>() };
        }

        if (InteropJson.Str(node, "rawContent") is { Length: > 0 } raw)
        {
            return new ConversationProviderPayload(
                InteropJson.ParseEnum(InteropJson.Str(node, "provider"), baseline?.ProviderKind ?? request.ProviderProfile.ProviderKind),
                raw,
                InteropJson.Str(node, "responseId") ?? baseline?.ResponseId,
                InteropJson.Int(node, "retryCount") ?? baseline?.RetryCount ?? 0,
                InteropJson.Bool(node, "assistantMessageWasStreamed", baseline?.AssistantMessageWasStreamed ?? false));
        }

        string responseId = InteropJson.Str(node, "responseId") ?? "interop-" + Guid.NewGuid().ToString("N");
        ChatResponse response = ChatResponseFromJson(node);
        return new ConversationProviderPayload(
            ProviderKind.OpenAiCompatible,
            ChatClientConversationProviderClient.WriteChatCompletion(response, responseId),
            responseId);
    }

    /// <summary>Reads <c>{ text, reasoning, toolCalls, usage }</c> into a chat response.</summary>
    public static ChatResponse ChatResponseFromJson(JsonNode? node)
    {
        List<AIContent> contents = [];
        if (InteropJson.Str(node, "reasoning") is { Length: > 0 } reasoning)
        {
            contents.Add(new TextReasoningContent(reasoning));
        }

        if (InteropJson.Str(node, "text") is { Length: > 0 } text)
        {
            contents.Add(new TextContent(text));
        }

        foreach (JsonNode? call in InteropJson.Arr(node, "toolCalls") ?? [])
        {
            string argumentsJson = InteropJson.Str(call, "argumentsJson")
                ?? call?["arguments"]?.ToJsonString()
                ?? "{}";
            contents.Add(new FunctionCallContent(
                InteropJson.Str(call, "id") ?? "call_" + Guid.NewGuid().ToString("N")[..8],
                InteropJson.RequiredStr(call, "name"),
                ChatClientConversationProviderClient.ParseArguments(argumentsJson)));
        }

        ChatResponse response = new(new ChatMessage(ChatRole.Assistant, contents))
        {
            ResponseId = InteropJson.Str(node, "responseId"),
            ModelId = InteropJson.Str(node, "modelId")
        };

        if (InteropJson.Obj(node, "usage") is { } usage)
        {
            response.Usage = new UsageDetails
            {
                InputTokenCount = InteropJson.Int(usage, "inputTokens") ?? InteropJson.Int(usage, "promptTokens"),
                OutputTokenCount = InteropJson.Int(usage, "outputTokens") ?? InteropJson.Int(usage, "completionTokens"),
                TotalTokenCount = InteropJson.Int(usage, "totalTokens"),
                CachedInputTokenCount = InteropJson.Int(usage, "cachedInputTokens") ?? InteropJson.Int(usage, "cachedPromptTokens")
            };
        }

        return response;
    }

    public static JsonElement? JsonElementOf(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        string text = node is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : node.ToJsonString();
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static JsonNode? TryParse(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }
}
