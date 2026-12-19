using System.Text.Json;

namespace StemCode.Infrastructure.Conversation;

internal static class OpenAiTransportCatalog
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly SemaphoreSlim Gate = new(1);
    private static JsonElement? snapshot;
    private static DateTimeOffset refreshAfter;

    public static async Task<JsonElement?> GetAsync(CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (DateTimeOffset.UtcNow < refreshAfter) return snapshot;
            try
            {
                using HttpResponseMessage response = await Client.GetAsync(
                    "https://models.dev/api.json", cancellationToken);
                response.EnsureSuccessStatusCode();
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                    snapshot = document.RootElement.Clone();
                refreshAfter = DateTimeOffset.UtcNow.AddHours(24);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
            {
                refreshAfter = DateTimeOffset.UtcNow.AddMinutes(10);
            }
            return snapshot;
        }
        finally { Gate.Release(); }
    }
}
