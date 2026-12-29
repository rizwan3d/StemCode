using System.Text.Json;
using System.Text.Json.Serialization;

namespace StemCode.Sdk;

/// <summary>Versioned wire format for serialized sessions.</summary>
internal sealed record StemSessionEnvelope(
    int Version,
    string AgentType,
    string AgentName,
    string SessionId,
    Dictionary<string, string> Metadata,
    string? State)
{
    public const int CurrentVersion = 1;

    public static string Serialize(StemSessionEnvelope envelope)
    {
        return JsonSerializer.Serialize(envelope, StemSessionJsonContext.Default.StemSessionEnvelope);
    }

    public static StemSessionEnvelope Deserialize(string serialized)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialized);

        StemSessionEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(serialized, StemSessionJsonContext.Default.StemSessionEnvelope);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("The serialized session is not valid JSON.", nameof(serialized), exception);
        }

        if (envelope is null ||
            string.IsNullOrWhiteSpace(envelope.SessionId) ||
            string.IsNullOrWhiteSpace(envelope.AgentType))
        {
            throw new ArgumentException("The serialized session is incomplete.", nameof(serialized));
        }

        if (envelope.Version > CurrentVersion)
        {
            throw new NotSupportedException(
                $"Serialized session version {envelope.Version} is newer than the supported version {CurrentVersion}.");
        }

        return envelope with { Metadata = envelope.Metadata ?? new Dictionary<string, string>(StringComparer.Ordinal) };
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StemSessionEnvelope))]
internal sealed partial class StemSessionJsonContext : JsonSerializerContext;
