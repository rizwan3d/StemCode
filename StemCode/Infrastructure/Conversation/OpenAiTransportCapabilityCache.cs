using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using StemCode.Domain.Models;

namespace StemCode.Infrastructure.Conversation;

internal static class OpenAiTransportCapabilityCache
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new();
    private static bool loaded;
    private sealed record Entry(OpenAiTransport Transport, DateTimeOffset Expires);
    private static string CachePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StemCode", "transport-capabilities.json");

    public static string Key(ProviderKind kind, Uri uri, string model) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            new JsonArray(kind.ToString(), uri.AbsoluteUri.TrimEnd('/'), model).ToJsonString())));

    public static OpenAiTransport? Get(string key)
    {
        lock (Gate)
        {
            Load();
            return Entries.TryGetValue(key, out var entry) && entry.Expires > DateTimeOffset.UtcNow &&
                entry.Transport is (OpenAiTransport.Responses or OpenAiTransport.ChatCompletions) ? entry.Transport : null;
        }
    }

    public static void Set(string key, OpenAiTransport transport)
    {
        lock (Gate)
        {
            Load();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (Entries.TryGetValue(key, out var existing) &&
                existing.Transport == transport && existing.Expires > now)
                return;

            foreach (string expired in Entries.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                Entries.Remove(expired);
            Entries[key] = new Entry(transport, now.AddDays(7));
            Save();
        }
    }

    public static void Remove(string key)
    {
        lock (Gate)
        {
            Load();
            if (Entries.Remove(key)) Save();
        }
    }

    private static void Load()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            if (!File.Exists(CachePath)) return;
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(CachePath));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (JsonProperty pair in document.RootElement.EnumerateObject())
            {
                if (pair.Value.ValueKind != JsonValueKind.Object ||
                    !pair.Value.TryGetProperty("Transport", out var transport) || transport.ValueKind != JsonValueKind.Number ||
                    !transport.TryGetInt32(out int value) ||
                    !pair.Value.TryGetProperty("Expires", out var expires) || expires.ValueKind != JsonValueKind.String ||
                    !expires.TryGetDateTimeOffset(out DateTimeOffset expiry) || expiry <= DateTimeOffset.UtcNow)
                    continue;
                if ((OpenAiTransport)value is OpenAiTransport.Responses or OpenAiTransport.ChatCompletions)
                    Entries[pair.Name] = new Entry((OpenAiTransport)value, expiry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
    }

    private static void Save()
    {
        string? temporary = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            temporary = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (FileStream stream = File.Create(temporary))
            using (Utf8JsonWriter writer = new(stream))
            {
                writer.WriteStartObject();
                foreach (var pair in Entries)
                {
                    writer.WriteStartObject(pair.Key);
                    writer.WriteNumber("Transport", (int)pair.Value.Transport);
                    writer.WriteString("Expires", pair.Value.Expires);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            File.Move(temporary, CachePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
