using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { kind.ToString(), uri.AbsoluteUri.TrimEnd('/'), model }))));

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
            Entries[key] = new Entry(transport, DateTimeOffset.UtcNow.AddDays(7));
            Save();
        }
    }

    public static void Remove(string key)
    {
        lock (Gate) { Load(); Entries.Remove(key); Save(); }
    }

    private static void Load()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            if (File.Exists(CachePath))
                foreach (var pair in JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(CachePath)) ?? new())
                    if (pair.Value.Expires > DateTimeOffset.UtcNow) Entries[pair.Key] = pair.Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            string temporary = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(Entries));
            File.Move(temporary, CachePath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
    }
}
