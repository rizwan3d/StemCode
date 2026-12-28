using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StemCode.Application.Models;

/// <summary>
/// JSON Schema that the final answer of a headless run must match
/// (<c>--output-schema</c>). Validation is implemented on <see cref="JsonDocument"/>
/// so it stays Native AOT compatible, and covers the commonly used subset of JSON
/// Schema: <c>type</c> (plus OpenAPI <c>nullable</c>), <c>enum</c>, <c>const</c>,
/// <c>properties</c>, <c>required</c>, <c>additionalProperties</c>, <c>items</c>,
/// <c>prefixItems</c>, length/size/range limits, <c>multipleOf</c>, <c>pattern</c>,
/// <c>uniqueItems</c>, <c>allOf</c>/<c>anyOf</c>/<c>oneOf</c>/<c>not</c>, and local
/// <c>$ref</c> pointers. Unsupported assertion keywords are rejected when the
/// schema is loaded so a CI run cannot silently accept an unchecked constraint.
/// </summary>
public sealed class StructuredOutputSchema
{
    private const int MaxErrors = 20;
    private const int MaxDepth = 64;
    private static readonly HashSet<string> UnsupportedAssertionKeywords =
    [
        "contains", "minContains", "maxContains", "propertyNames", "patternProperties",
        "unevaluatedProperties", "unevaluatedItems", "dependentRequired",
        "dependentSchemas", "dependencies", "if", "then", "else", "contentSchema"
    ];
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(1);
    private static readonly JsonWriterOptions CompactWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly JsonElement _root;

    private StructuredOutputSchema(JsonElement root)
    {
        _root = root;
        SchemaJson = ToCompactJson(root);
    }

    /// <summary>The schema as compact JSON.</summary>
    public string SchemaJson { get; }

    public static StructuredOutputSchema Parse(string schemaJson)
    {
        ArgumentNullException.ThrowIfNull(schemaJson);

        JsonElement root;
        try
        {
            using JsonDocument document = JsonDocument.Parse(schemaJson);
            root = document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"The output schema is not valid JSON: {exception.Message}", exception);
        }

        if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
        {
            throw new ArgumentException("The output schema must be a JSON object or boolean.");
        }

        CheckSupportedKeywords(root);
        return new StructuredOutputSchema(root);
    }

    private static void CheckSupportedKeywords(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty keyword in schema.EnumerateObject())
        {
            if (UnsupportedAssertionKeywords.Contains(keyword.Name))
            {
                throw new ArgumentException($"The output schema keyword '{keyword.Name}' is not supported.");
            }

            if (keyword.Name is "properties" or "$defs" or "definitions")
            {
                if (keyword.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty child in keyword.Value.EnumerateObject())
                    {
                        CheckSupportedKeywords(child.Value);
                    }
                }
            }
            else if (keyword.Name is "items" or "additionalItems" or "additionalProperties" or "not")
            {
                if (keyword.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement child in keyword.Value.EnumerateArray())
                    {
                        CheckSupportedKeywords(child);
                    }
                }
                else
                {
                    CheckSupportedKeywords(keyword.Value);
                }
            }
            else if ((keyword.Name is "prefixItems" or "allOf" or "anyOf" or "oneOf") &&
                keyword.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement child in keyword.Value.EnumerateArray())
                {
                    CheckSupportedKeywords(child);
                }
            }
        }
    }

    /// <summary>System prompt section telling the main agent how to format its final answer.</summary>
    public string CreateSystemPromptInstruction()
    {
        return $"""
            # Structured final output

            This run requires a machine-readable final answer. Do the task with tools as usual, then make your final message a single JSON value that conforms to the JSON Schema below. The final message must contain only that JSON: no Markdown code fences and no text before or after it.

            JSON Schema:
            {SchemaJson}
            """;
    }

    /// <summary>Follow-up prompt asking the model to fix a final answer that failed validation.</summary>
    public string CreateCorrectionPrompt(IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);

        StringBuilder builder = new();
        builder.AppendLine("Your final message did not match the required JSON Schema:");
        foreach (string error in errors)
        {
            builder.Append("- ").AppendLine(error);
        }

        builder.AppendLine();
        builder.AppendLine("Reply again with only a single JSON value that conforms to this schema, with no code fences or other text:");
        builder.Append(SchemaJson);
        return builder.ToString();
    }

    /// <summary>
    /// Validates a final assistant message. The JSON may be the whole message, the
    /// contents of a Markdown code fence, or the outermost object/array in the text.
    /// </summary>
    public StructuredOutputValidationResult Validate(string? responseText)
    {
        JsonDocument? document = TryParseResponse(responseText);
        if (document is null)
        {
            return StructuredOutputValidationResult.Failure(["The final message is not valid JSON."]);
        }

        using (document)
        {
            List<string> errors = [];
            ValidateValue(document.RootElement, _root, "$", errors, depth: 0);
            return errors.Count == 0
                ? StructuredOutputValidationResult.Success(ToCompactJson(document.RootElement))
                : StructuredOutputValidationResult.Failure(errors.Take(MaxErrors).ToArray());
        }
    }

    private static JsonDocument? TryParseResponse(string? responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return null;
        }

        foreach (string candidate in GetJsonCandidates(responseText.Trim()))
        {
            try
            {
                return JsonDocument.Parse(candidate);
            }
            catch (JsonException)
            {
                // Not JSON; try the next, narrower candidate.
            }
        }

        return null;
    }

    private static IEnumerable<string> GetJsonCandidates(string text)
    {
        yield return text;

        int fenceStart = text.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            int contentStart = text.IndexOf('\n', fenceStart);
            int fenceEnd = contentStart < 0
                ? -1
                : text.IndexOf("```", contentStart, StringComparison.Ordinal);
            if (fenceEnd > contentStart)
            {
                yield return text[(contentStart + 1)..fenceEnd];
            }
        }

        int start = text.IndexOfAny(['{', '[']);
        int end = text.LastIndexOfAny(['}', ']']);
        if (start >= 0 && end > start)
        {
            yield return text[start..(end + 1)];
        }
    }

    private void ValidateValue(
        JsonElement value,
        JsonElement schema,
        string path,
        List<string> errors,
        int depth)
    {
        if (errors.Count >= MaxErrors)
        {
            return;
        }

        if (depth > MaxDepth)
        {
            errors.Add($"{path}: the schema is nested too deeply to validate.");
            return;
        }

        switch (schema.ValueKind)
        {
            case JsonValueKind.True:
                return;
            case JsonValueKind.False:
                errors.Add($"{path}: no value is allowed here.");
                return;
            case JsonValueKind.Object:
                break;
            default:
                return;
        }

        if (schema.TryGetProperty("$ref", out JsonElement reference) &&
            reference.ValueKind == JsonValueKind.String)
        {
            string pointer = reference.GetString()!;
            if (TryResolveReference(pointer, out JsonElement target))
            {
                ValidateValue(value, target, path, errors, depth + 1);
            }
            else
            {
                errors.Add($"{path}: the schema reference '{pointer}' cannot be resolved; only local references such as '#/$defs/name' are supported.");
            }
        }

        if (schema.TryGetProperty("type", out JsonElement type) &&
            !(value.ValueKind == JsonValueKind.Null && IsTrue(schema, "nullable")) &&
            !MatchesType(value, type))
        {
            errors.Add($"{path}: expected {DescribeType(type)} but found {DescribeValueKind(value)}.");
            return;
        }

        if (schema.TryGetProperty("enum", out JsonElement allowedValues) &&
            allowedValues.ValueKind == JsonValueKind.Array &&
            !allowedValues.EnumerateArray().Any(allowed => JsonElement.DeepEquals(allowed, value)))
        {
            errors.Add($"{path}: value must be one of {ToCompactJson(allowedValues)}.");
        }

        if (schema.TryGetProperty("const", out JsonElement constant) &&
            !JsonElement.DeepEquals(constant, value))
        {
            errors.Add($"{path}: value must be {ToCompactJson(constant)}.");
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                ValidateString(value.GetString()!, schema, path, errors);
                break;
            case JsonValueKind.Number:
                ValidateNumber(value, schema, path, errors);
                break;
            case JsonValueKind.Object:
                ValidateObject(value, schema, path, errors, depth);
                break;
            case JsonValueKind.Array:
                ValidateArray(value, schema, path, errors, depth);
                break;
        }

        ValidateCombinators(value, schema, path, errors, depth);
    }

    private static void ValidateString(
        string text,
        JsonElement schema,
        string path,
        List<string> errors)
    {
        int length = text.EnumerateRunes().Count();
        if (TryGetNumber(schema, "minLength", out double minLength) && length < minLength)
        {
            errors.Add($"{path}: must be at least {FormatNumber(minLength)} character(s) long.");
        }

        if (TryGetNumber(schema, "maxLength", out double maxLength) && length > maxLength)
        {
            errors.Add($"{path}: must be at most {FormatNumber(maxLength)} character(s) long.");
        }

        if (schema.TryGetProperty("pattern", out JsonElement pattern) &&
            pattern.ValueKind == JsonValueKind.String)
        {
            string expression = pattern.GetString()!;
            try
            {
                if (!Regex.IsMatch(text, expression, RegexOptions.None, PatternTimeout))
                {
                    errors.Add($"{path}: must match the pattern '{expression}'.");
                }
            }
            catch (ArgumentException)
            {
                errors.Add($"{path}: the schema pattern '{expression}' is not a valid regular expression.");
            }
            catch (RegexMatchTimeoutException)
            {
                errors.Add($"{path}: timed out matching the pattern '{expression}'.");
            }
        }
    }

    private static void ValidateNumber(
        JsonElement value,
        JsonElement schema,
        string path,
        List<string> errors)
    {
        if (!value.TryGetDouble(out double number))
        {
            return;
        }

        if (TryGetNumber(schema, "minimum", out double minimum) && number < minimum)
        {
            errors.Add($"{path}: must be greater than or equal to {FormatNumber(minimum)}.");
        }

        if (TryGetNumber(schema, "maximum", out double maximum) && number > maximum)
        {
            errors.Add($"{path}: must be less than or equal to {FormatNumber(maximum)}.");
        }

        if (TryGetNumber(schema, "exclusiveMinimum", out double exclusiveMinimum) && number <= exclusiveMinimum)
        {
            errors.Add($"{path}: must be greater than {FormatNumber(exclusiveMinimum)}.");
        }

        if (TryGetNumber(schema, "exclusiveMaximum", out double exclusiveMaximum) && number >= exclusiveMaximum)
        {
            errors.Add($"{path}: must be less than {FormatNumber(exclusiveMaximum)}.");
        }

        if (TryGetNumber(schema, "multipleOf", out double multipleOf) && multipleOf > 0)
        {
            double quotient = number / multipleOf;
            if (Math.Abs(quotient - Math.Round(quotient)) > 1e-9)
            {
                errors.Add($"{path}: must be a multiple of {FormatNumber(multipleOf)}.");
            }
        }
    }

    private void ValidateObject(
        JsonElement value,
        JsonElement schema,
        string path,
        List<string> errors,
        int depth)
    {
        bool hasProperties = schema.TryGetProperty("properties", out JsonElement properties) &&
            properties.ValueKind == JsonValueKind.Object;
        bool hasAdditionalProperties = schema.TryGetProperty("additionalProperties", out JsonElement additionalProperties);

        if (schema.TryGetProperty("required", out JsonElement required) &&
            required.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement name in required.EnumerateArray())
            {
                if (name.ValueKind == JsonValueKind.String &&
                    !value.TryGetProperty(name.GetString()!, out _))
                {
                    errors.Add($"{path}: missing required property '{name.GetString()}'.");
                }
            }
        }

        int propertyCount = 0;
        foreach (JsonProperty property in value.EnumerateObject())
        {
            propertyCount++;
            string propertyPath = AppendPropertyPath(path, property.Name);
            if (hasProperties && properties.TryGetProperty(property.Name, out JsonElement propertySchema))
            {
                ValidateValue(property.Value, propertySchema, propertyPath, errors, depth + 1);
            }
            else if (hasAdditionalProperties)
            {
                if (additionalProperties.ValueKind == JsonValueKind.False)
                {
                    errors.Add($"{path}: property '{property.Name}' is not allowed.");
                }
                else
                {
                    ValidateValue(property.Value, additionalProperties, propertyPath, errors, depth + 1);
                }
            }
        }

        if (TryGetNumber(schema, "minProperties", out double minProperties) && propertyCount < minProperties)
        {
            errors.Add($"{path}: must have at least {FormatNumber(minProperties)} propert(ies).");
        }

        if (TryGetNumber(schema, "maxProperties", out double maxProperties) && propertyCount > maxProperties)
        {
            errors.Add($"{path}: must have at most {FormatNumber(maxProperties)} propert(ies).");
        }
    }

    private void ValidateArray(
        JsonElement value,
        JsonElement schema,
        string path,
        List<string> errors,
        int depth)
    {
        JsonElement prefixItems = default;
        int prefixCount = 0;
        if (schema.TryGetProperty("prefixItems", out JsonElement prefix) &&
            prefix.ValueKind == JsonValueKind.Array)
        {
            prefixItems = prefix;
            prefixCount = prefix.GetArrayLength();
        }

        JsonElement itemSchema = default;
        bool hasItemSchema = false;
        if (schema.TryGetProperty("items", out JsonElement items))
        {
            if (items.ValueKind == JsonValueKind.Array)
            {
                // Draft 4-7 tuple form: "items" is the prefix, "additionalItems" the rest.
                prefixItems = items;
                prefixCount = items.GetArrayLength();
                hasItemSchema = schema.TryGetProperty("additionalItems", out itemSchema);
            }
            else
            {
                itemSchema = items;
                hasItemSchema = true;
            }
        }

        int index = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            string itemPath = $"{path}[{index.ToString(CultureInfo.InvariantCulture)}]";
            if (index < prefixCount)
            {
                ValidateValue(item, prefixItems[index], itemPath, errors, depth + 1);
            }
            else if (hasItemSchema)
            {
                ValidateValue(item, itemSchema, itemPath, errors, depth + 1);
            }

            index++;
        }

        if (TryGetNumber(schema, "minItems", out double minItems) && index < minItems)
        {
            errors.Add($"{path}: must contain at least {FormatNumber(minItems)} item(s).");
        }

        if (TryGetNumber(schema, "maxItems", out double maxItems) && index > maxItems)
        {
            errors.Add($"{path}: must contain at most {FormatNumber(maxItems)} item(s).");
        }

        if (IsTrue(schema, "uniqueItems"))
        {
            JsonElement[] elements = value.EnumerateArray().ToArray();
            for (int first = 0; first < elements.Length; first++)
            {
                for (int second = first + 1; second < elements.Length; second++)
                {
                    if (JsonElement.DeepEquals(elements[first], elements[second]))
                    {
                        errors.Add($"{path}: items must be unique; items {first.ToString(CultureInfo.InvariantCulture)} and {second.ToString(CultureInfo.InvariantCulture)} are equal.");
                        return;
                    }
                }
            }
        }
    }

    private void ValidateCombinators(
        JsonElement value,
        JsonElement schema,
        string path,
        List<string> errors,
        int depth)
    {
        if (schema.TryGetProperty("allOf", out JsonElement allOf) &&
            allOf.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement subschema in allOf.EnumerateArray())
            {
                ValidateValue(value, subschema, path, errors, depth + 1);
            }
        }

        if (schema.TryGetProperty("anyOf", out JsonElement anyOf) &&
            anyOf.ValueKind == JsonValueKind.Array &&
            !anyOf.EnumerateArray().Any(subschema => Matches(value, subschema, depth)))
        {
            errors.Add($"{path}: value does not match any of the allowed schemas (anyOf).");
        }

        if (schema.TryGetProperty("oneOf", out JsonElement oneOf) &&
            oneOf.ValueKind == JsonValueKind.Array)
        {
            int matchCount = oneOf.EnumerateArray().Count(subschema => Matches(value, subschema, depth));
            if (matchCount != 1)
            {
                errors.Add(matchCount == 0
                    ? $"{path}: value does not match any of the schemas in oneOf."
                    : $"{path}: value matches {matchCount.ToString(CultureInfo.InvariantCulture)} schemas in oneOf; exactly one is required.");
            }
        }

        if (schema.TryGetProperty("not", out JsonElement not) &&
            Matches(value, not, depth))
        {
            errors.Add($"{path}: value must not match the schema in 'not'.");
        }
    }

    private bool Matches(JsonElement value, JsonElement schema, int depth)
    {
        List<string> scratch = [];
        ValidateValue(value, schema, "$", scratch, depth + 1);
        return scratch.Count == 0;
    }

    private bool TryResolveReference(string reference, out JsonElement target)
    {
        target = default;
        if (!reference.StartsWith('#'))
        {
            return false;
        }

        string pointer = Uri.UnescapeDataString(reference[1..]);
        JsonElement current = _root;
        if (pointer.Length > 0)
        {
            if (pointer[0] != '/')
            {
                return false;
            }

            foreach (string rawSegment in pointer[1..].Split('/'))
            {
                string segment = rawSegment
                    .Replace("~1", "/", StringComparison.Ordinal)
                    .Replace("~0", "~", StringComparison.Ordinal);
                if (current.ValueKind == JsonValueKind.Object &&
                    current.TryGetProperty(segment, out JsonElement next))
                {
                    current = next;
                }
                else if (current.ValueKind == JsonValueKind.Array &&
                    int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                    index < current.GetArrayLength())
                {
                    current = current[index];
                }
                else
                {
                    return false;
                }
            }
        }

        target = current;
        return true;
    }

    private static bool MatchesType(JsonElement value, JsonElement type)
    {
        return type.ValueKind switch
        {
            JsonValueKind.String => MatchesTypeName(value, type.GetString()!),
            JsonValueKind.Array => type.EnumerateArray().Any(name =>
                name.ValueKind == JsonValueKind.String && MatchesTypeName(value, name.GetString()!)),
            _ => true
        };
    }

    private static bool MatchesTypeName(JsonElement value, string typeName)
    {
        return typeName switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && IsInteger(value),
            _ => true
        };
    }

    private static bool IsInteger(JsonElement value)
    {
        if (value.TryGetInt64(out _))
        {
            return true;
        }

        return value.TryGetDouble(out double number) &&
            double.IsFinite(number) &&
            Math.Floor(number) == number;
    }

    private static string DescribeType(JsonElement type)
    {
        return type.ValueKind switch
        {
            JsonValueKind.String => type.GetString()!,
            JsonValueKind.Array => string.Join(
                " or ",
                type.EnumerateArray()
                    .Where(static name => name.ValueKind == JsonValueKind.String)
                    .Select(static name => name.GetString())),
            _ => "a valid type"
        };
    }

    private static string DescribeValueKind(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Object => "object",
            JsonValueKind.Array => "array",
            JsonValueKind.String => "string",
            JsonValueKind.Number => IsInteger(value) ? "integer" : "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null => "null",
            _ => "nothing"
        };
    }

    private static bool IsTrue(JsonElement schema, string propertyName)
    {
        return schema.TryGetProperty(propertyName, out JsonElement value) &&
            value.ValueKind == JsonValueKind.True;
    }

    private static bool TryGetNumber(JsonElement schema, string propertyName, out double number)
    {
        number = 0;
        return schema.TryGetProperty(propertyName, out JsonElement value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out number);
    }

    private static string FormatNumber(double number)
    {
        return number.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string AppendPropertyPath(string path, string name)
    {
        bool isSimpleName = name.Length > 0 &&
            (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
            name.All(static character => char.IsAsciiLetterOrDigit(character) || character == '_');
        return isSimpleName
            ? $"{path}.{name}"
            : $"{path}['{name.Replace("'", "\\'", StringComparison.Ordinal)}']";
    }

    private static string ToCompactJson(JsonElement element)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, CompactWriterOptions))
        {
            element.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>Outcome of validating a final answer against a <see cref="StructuredOutputSchema"/>.</summary>
public sealed class StructuredOutputValidationResult
{
    private StructuredOutputValidationResult(
        string? normalizedJson,
        IReadOnlyList<string> errors)
    {
        NormalizedJson = normalizedJson;
        Errors = errors;
    }

    public bool IsValid => Errors.Count == 0;

    /// <summary>The validated value as compact JSON, or null when validation failed.</summary>
    public string? NormalizedJson { get; }

    public IReadOnlyList<string> Errors { get; }

    internal static StructuredOutputValidationResult Success(string normalizedJson)
    {
        return new StructuredOutputValidationResult(normalizedJson, []);
    }

    internal static StructuredOutputValidationResult Failure(IReadOnlyList<string> errors)
    {
        return new StructuredOutputValidationResult(null, errors);
    }
}
