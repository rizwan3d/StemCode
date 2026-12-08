using System.Text;
using System.Text.Json;

namespace StemCode.Web;

/// <summary>Renders a stored conversation as a JSON, Markdown, or plain-text download.</summary>
public static class ConversationExporter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static (byte[] Content, string ContentType, string Extension) Export(WebConversation conversation, string? format) =>
        (format ?? "json").ToLowerInvariant() switch
        {
            "md" or "markdown" => (Encoding.UTF8.GetBytes(ToMarkdown(conversation)), "text/markdown; charset=utf-8", ".md"),
            "txt" or "text" => (Encoding.UTF8.GetBytes(ToText(conversation)), "text/plain; charset=utf-8", ".txt"),
            "json" => (JsonSerializer.SerializeToUtf8Bytes(conversation, Json), "application/json; charset=utf-8", ".json"),
            _ => throw new ArgumentException("Export format must be json, md, or txt.")
        };

    public static string FileName(WebConversation conversation, string extension)
    {
        string name = string.Concat(conversation.Title.Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).Trim();
        return (string.IsNullOrWhiteSpace(name) ? "stemcode-session" : name) + extension;
    }

    public static string ToMarkdown(WebConversation conversation)
    {
        StringBuilder builder = new();
        builder.Append("# ").AppendLine(conversation.Title).AppendLine();
        builder.Append("- Workspace: `").Append(conversation.Workspace).AppendLine("`");
        builder.Append("- Created: ").AppendLine(conversation.CreatedAt.ToString("u"));
        if (conversation.Tags.Count > 0)
            builder.Append("- Tags: ").AppendLine(string.Join(", ", conversation.Tags.Select(tag => "#" + tag)));
        builder.AppendLine();

        foreach (WebEvent item in Ordered(conversation))
        {
            switch (item.Type)
            {
                case "message" when item.Role == "user":
                    builder.AppendLine("## You").AppendLine().AppendLine(item.Content).AppendLine();
                    break;
                case "message":
                    builder.AppendLine("## StemCode").AppendLine().AppendLine(item.Content).AppendLine();
                    break;
                case "reasoning":
                    builder.AppendLine("<details><summary>Thinking</summary>").AppendLine()
                        .AppendLine(item.Content).AppendLine().AppendLine("</details>").AppendLine();
                    break;
                case "tool" or "tool-result":
                    builder.Append("<details><summary>Tool: ").Append(item.Name ?? "tool").AppendLine("</summary>").AppendLine();
                    AppendFence(builder, "json", item.Type == "tool" ? item.Content : string.Empty);
                    AppendFence(builder, "text", item.Type == "tool" ? item.Result : item.Content);
                    builder.AppendLine("</details>").AppendLine();
                    break;
                case "plan":
                    builder.AppendLine("**Execution plan**").AppendLine();
                    AppendFence(builder, "json", item.Content);
                    break;
                case "interaction":
                    builder.Append("> **").Append(item.Content).Append("** — ").AppendLine(item.Result ?? item.Status).AppendLine();
                    break;
                case "status" when item.Status is "error" or "cancelled" or "warning":
                    builder.Append("> ").AppendLine(item.Content).AppendLine();
                    break;
            }
        }

        return builder.ToString().TrimEnd() + Environment.NewLine;
    }

    public static string ToText(WebConversation conversation)
    {
        StringBuilder builder = new();
        builder.AppendLine(conversation.Title).AppendLine(new string('=', Math.Min(conversation.Title.Length, 80)))
            .Append("Workspace: ").AppendLine(conversation.Workspace).AppendLine();
        foreach (WebEvent item in Ordered(conversation).Where(item => item.Type == "message"))
        {
            builder.AppendLine(item.Role == "user" ? "You:" : "StemCode:").AppendLine(item.Content).AppendLine();
        }
        return builder.ToString().TrimEnd() + Environment.NewLine;
    }

    private static IEnumerable<WebEvent> Ordered(WebConversation conversation) =>
        conversation.Events.OrderBy(item => item.Sequence);

    private static void AppendFence(StringBuilder builder, string language, string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        // Use a fence longer than any backtick run in the content so it cannot be closed early.
        int longest = 0, run = 0;
        foreach (char character in content)
        {
            run = character == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        string fence = new('`', Math.Max(3, longest + 1));
        builder.Append(fence).AppendLine(language).AppendLine(content.TrimEnd()).AppendLine(fence).AppendLine();
    }
}
