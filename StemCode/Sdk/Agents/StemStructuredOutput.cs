using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using StemCode.Application.Models;

namespace StemCode.Sdk;

/// <summary>Thrown when an answer does not match the requested JSON Schema.</summary>
public sealed class StemStructuredOutputException : Exception
{
    public StemStructuredOutputException(string responseText, IReadOnlyList<string> errors)
        : base("The agent's answer did not match the required JSON Schema: " + string.Join("; ", errors))
    {
        ResponseText = responseText;
        Errors = errors;
    }

    public string ResponseText { get; }

    public IReadOnlyList<string> Errors { get; }
}

internal static class StemStructuredOutput
{
    public static string CreateSchema<T>(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        JsonNode schema = typeInfo.GetJsonSchemaAsNode(new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true
        });
        return schema.ToJsonString();
    }

    public static T Deserialize<T>(string text, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);

        // Reuse the schema-free extraction rules: whole text, fenced block, or outermost JSON value.
        StructuredOutputValidationResult extracted = StructuredOutputSchema.Parse("{}").Validate(text);
        if (!extracted.IsValid)
        {
            throw new StemStructuredOutputException(text, extracted.Errors);
        }

        try
        {
            return JsonSerializer.Deserialize(extracted.NormalizedJson!, typeInfo)
                ?? throw new StemStructuredOutputException(text, ["The answer deserialized to null."]);
        }
        catch (JsonException exception)
        {
            throw new StemStructuredOutputException(text, [exception.Message]);
        }
    }
}
