using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StemCode.Application.Exceptions;

namespace StemCode.Infrastructure.Conversation;

internal static class ChatCompletionEventStreamParser
{
    public static async Task<StreamingResponseReadResult> ReadResponseBodyAsync(
        Stream stream, Func<string, CancellationToken, Task>? onChunk, CancellationToken cancellationToken)
    {
        using StreamReader reader = new(stream, leaveOpen: true);
        StringBuilder raw = new();
        StringBuilder data = new();
        JsonObject result = new();
        SortedDictionary<int, JsonObject> choices = [];
        Dictionary<int, SortedDictionary<int, JsonObject>> tools = [];
        Dictionary<(JsonObject Target, string Key), StringBuilder> fragments = [];
        bool streamed = false, isSse = false, finished = false;

        void Append(JsonObject target, string key, string value)
        {
            if (!fragments.TryGetValue((target, key), out StringBuilder? buffer))
                fragments[(target, key)] = buffer = new StringBuilder();
            buffer.Append(value);
        }

        async Task ConsumeAsync()
        {
            string payload = data.ToString().Trim();
            data.Clear();
            if (payload.Length == 0) return;
            if (payload == "[DONE]") { finished = true; return; }
            JsonObject chunk = JsonNode.Parse(payload)!.AsObject();
            if (chunk["error"] is JsonNode error)
                throw new ConversationProviderException(error.ToJsonString());
            foreach (string key in new[] { "id", "model", "created", "usage" })
                if (chunk[key] is JsonNode value) result[key] = value.DeepClone();
            if (chunk["choices"] is not JsonArray entries) return;
            foreach (JsonNode? entry in entries)
            {
                if (entry is not JsonObject choice) continue;
                int index = choice["index"]?.GetValue<int>() ?? 0;
                if (!choices.TryGetValue(index, out JsonObject? target))
                {
                    target = new JsonObject { ["index"] = index, ["message"] = new JsonObject { ["role"] = "assistant" } };
                    choices[index] = target;
                    tools[index] = [];
                }
                if (choice["finish_reason"] is JsonNode reason)
                    target["finish_reason"] = reason.DeepClone();
                if (choice["delta"] is not JsonObject delta) continue;
                JsonObject message = target["message"]!.AsObject();
                foreach (string key in new[] { "content", "reasoning_content", "refusal" })
                {
                    if (delta[key] is not JsonValue value || !value.TryGetValue<string>(out string? part) || string.IsNullOrEmpty(part)) continue;
                    Append(message, key, part);
                    if (key == "content" && index == 0 && onChunk is not null)
                    {
                        await onChunk(part, cancellationToken);
                        streamed = true;
                    }
                }
                if (delta["reasoning_details"] is JsonArray details)
                {
                    if (message["reasoning_details"] is not JsonArray accumulated)
                    {
                        accumulated = new JsonArray();
                        message["reasoning_details"] = accumulated;
                    }
                    foreach (JsonNode? detail in details) accumulated.Add(detail?.DeepClone());
                }
                if (delta["tool_calls"] is not JsonArray calls) continue;
                foreach (JsonNode? item in calls)
                {
                    if (item is not JsonObject call) continue;
                    int toolIndex = call["index"]?.GetValue<int>() ?? 0;
                    if (!tools[index].TryGetValue(toolIndex, out JsonObject? tool))
                    {
                        tool = new JsonObject { ["type"] = "function", ["function"] = new JsonObject() };
                        tools[index][toolIndex] = tool;
                    }
                    if (call["id"] is JsonValue id) Append(tool, "id", id.GetValue<string>());
                    if (call["function"] is JsonObject function)
                        foreach (string key in new[] { "name", "arguments" })
                            if (function[key] is JsonValue fragment) Append(tool["function"]!.AsObject(), key, fragment.GetValue<string>());
                }
            }
        }

        while (!finished && await reader.ReadLineAsync(cancellationToken) is string line)
        {
            if (!isSse && !line.StartsWith("data:", StringComparison.Ordinal)) raw.AppendLine(line);
            if (line.Length == 0) await ConsumeAsync();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (!isSse) raw.Clear();
                isSse = true;
                if (data.Length > 0) data.Append('\n');
                data.Append(line[5..].TrimStart(' '));
            }
        }
        await ConsumeAsync();
        if (!isSse) return new StreamingResponseReadResult(raw.ToString(), false);
        if (!finished && (choices.Count == 0 || choices.Values.Any(c => c["finish_reason"] is null)))
            throw new ConversationProviderException("The chat completion stream ended before completion.");
        foreach (var fragment in fragments)
            fragment.Key.Target[fragment.Key.Key] = fragment.Value.ToString();
        JsonArray output = new();
        foreach (var pair in choices)
        {
            if (tools[pair.Key].Count > 0)
            {
                JsonArray calls = new();
                foreach (JsonObject tool in tools[pair.Key].Values) calls.Add(tool);
                pair.Value["message"]!["tool_calls"] = calls;
            }
            output.Add(pair.Value);
        }
        result["choices"] = output;
        return new StreamingResponseReadResult(result.ToJsonString(), streamed);
    }

}
