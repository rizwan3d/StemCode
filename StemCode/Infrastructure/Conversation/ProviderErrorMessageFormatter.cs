using StemCode.Domain.Models;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace StemCode.Infrastructure.Conversation;

internal static class ProviderErrorMessageFormatter
{
    private const int MaxDetailLength = 500;

    public static string FormatHttpFailure(
        ProviderKind providerKind,
        HttpStatusCode statusCode,
        string responseBody,
        ProviderRateLimitInfo rateLimitInfo = default)
    {
        string providerName = providerKind.ToDisplayName();
        string status = $"HTTP {(int)statusCode}";
        string? detail = ExtractDetail(responseBody);

        if (detail is not null)
        {
            string message = $"{providerName} request failed ({status}): {detail}";
            return statusCode == HttpStatusCode.TooManyRequests
                ? AppendRateLimitInfo(message, rateLimitInfo)
                : message;
        }

        string guidance = statusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                " Check the configured credentials and account access.",
            _ => string.Empty
        };

        string fallbackMessage = $"{providerName} request failed ({status}).{guidance}";
        return statusCode == HttpStatusCode.TooManyRequests
            ? AppendRateLimitInfo(fallbackMessage + " The provider rate limit was reached.", rateLimitInfo)
            : fallbackMessage;
    }

    public static string FormatProcessFailure(string providerName, string detail)
    {
        string? extractedDetail = ExtractDetail(detail);
        return extractedDetail is null
            ? $"{providerName} failed to complete the request."
            : $"{providerName} failed to complete the request: {extractedDetail}";
    }

    internal static string? ExtractDetail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        try
        {
            using JsonDocument document = JsonDocument.Parse(trimmed);
            return ExtractJsonDetail(document.RootElement);
        }
        catch (JsonException)
        {
            return Truncate(NormalizeWhitespace(trimmed));
        }
    }

    private static string? ExtractJsonDetail(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return root.ValueKind == JsonValueKind.String
                ? NormalizeAndTruncate(root.GetString())
                : null;
        }

        if (root.TryGetProperty("error", out JsonElement error))
        {
            string? errorDetail = error.ValueKind switch
            {
                JsonValueKind.String => NormalizeAndTruncate(error.GetString()),
                JsonValueKind.Object => ExtractErrorObject(error),
                _ => null
            };
            if (errorDetail is not null)
            {
                return errorDetail;
            }
        }

        foreach (string propertyName in new[] { "message", "detail", "result" })
        {
            string? message = GetString(root, propertyName);
            if (!string.IsNullOrWhiteSpace(message))
            {
                return NormalizeAndTruncate(message);
            }
        }

        return FormatStopReason(GetString(root, "stop_reason"));
    }

    private static string? ExtractErrorObject(JsonElement error)
    {
        string? message = GetString(error, "message")
            ?? GetString(error, "detail")
            ?? GetString(error, "error");
        string? code = GetScalarText(error, "code") ?? GetString(error, "type");

        if (!string.IsNullOrWhiteSpace(message))
        {
            string normalizedMessage = NormalizeWhitespace(message);
            if (!string.IsNullOrWhiteSpace(code) &&
                !normalizedMessage.Contains(code, StringComparison.OrdinalIgnoreCase))
            {
                normalizedMessage += $" (code: {NormalizeWhitespace(code)})";
            }

            return Truncate(normalizedMessage);
        }

        return !string.IsNullOrWhiteSpace(code)
            ? Truncate($"Provider error code: {NormalizeWhitespace(code)}")
            : null;
    }

    private static string? FormatStopReason(string? stopReason)
    {
        if (string.IsNullOrWhiteSpace(stopReason))
        {
            return null;
        }

        return stopReason.Trim().ToLowerInvariant() switch
        {
            "stop_sequence" =>
                "The provider stopped before generating a response (stop reason: stop_sequence). " +
                "Try again; if this continues, start a new session or select another model.",
            "max_tokens" =>
                "The response reached the provider's output-token limit before it completed.",
            "refusal" => "The provider refused the request.",
            string normalized => $"The provider stopped without a response (stop reason: {Truncate(normalized)})."
        };
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) &&
            property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
    }

    private static string? GetScalarText(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
    }

    private static string? NormalizeAndTruncate(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? null
            : Truncate(NormalizeWhitespace(value));
    }

    private static string NormalizeWhitespace(string value)
    {
        return string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Truncate(string value)
    {
        return value.Length <= MaxDetailLength
            ? value
            : value[..(MaxDetailLength - 3)] + "...";
    }

    private static string AppendRateLimitInfo(
        string message,
        ProviderRateLimitInfo rateLimitInfo)
    {
        if (rateLimitInfo.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero)
        {
            return $"{EnsureSentenceEnding(message)} Retry after {FormatDuration(retryAfter)}.";
        }

        if (rateLimitInfo.ResetsAt is { } resetsAt)
        {
            string resetTimestamp = resetsAt.UtcDateTime.ToString(
                "yyyy-MM-dd HH:mm:ss 'UTC'",
                CultureInfo.InvariantCulture);
            return $"{EnsureSentenceEnding(message)} Rate limit resets at {resetTimestamp}.";
        }

        return $"{EnsureSentenceEnding(message)} The provider did not report a reset time.";
    }

    private static string EnsureSentenceEnding(string value)
    {
        return value.EndsWith('.') || value.EndsWith('!') || value.EndsWith('?')
            ? value
            : value + ".";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromSeconds(1))
        {
            return "less than a second";
        }

        int totalSeconds = (int)Math.Ceiling(duration.TotalSeconds);
        int days = totalSeconds / 86_400;
        int hours = totalSeconds % 86_400 / 3_600;
        int minutes = totalSeconds % 3_600 / 60;
        int seconds = totalSeconds % 60;
        List<string> parts = [];

        AddDurationPart(parts, days, "day");
        AddDurationPart(parts, hours, "hour");
        AddDurationPart(parts, minutes, "minute");
        AddDurationPart(parts, seconds, "second");
        return string.Join(' ', parts.Take(2));
    }

    private static void AddDurationPart(List<string> parts, int value, string unit)
    {
        if (value > 0)
        {
            parts.Add($"{value} {unit}{(value == 1 ? string.Empty : "s")}");
        }
    }
}

internal readonly record struct ProviderRateLimitInfo(
    TimeSpan? RetryAfter,
    DateTimeOffset? ResetsAt)
{
    public static ProviderRateLimitInfo FromHeaders(
        HttpResponseHeaders headers,
        DateTimeOffset now)
    {
        if (headers.RetryAfter?.Delta is { } retryAfter && retryAfter > TimeSpan.Zero)
        {
            return new ProviderRateLimitInfo(retryAfter, now + retryAfter);
        }

        if (headers.RetryAfter?.Date is { } retryAt)
        {
            return new ProviderRateLimitInfo(
                retryAt > now ? retryAt - now : null,
                retryAt);
        }

        DateTimeOffset? latestReset = null;
        foreach (string headerName in new[]
        {
            "x-ratelimit-reset-requests",
            "x-ratelimit-reset-tokens",
            "x-ratelimit-reset",
            "ratelimit-reset"
        })
        {
            if (!headers.TryGetValues(headerName, out IEnumerable<string>? values))
            {
                continue;
            }

            foreach (string value in values)
            {
                DateTimeOffset? reset = ParseReset(value, now);
                if (reset is not null && (latestReset is null || reset > latestReset))
                {
                    latestReset = reset;
                }
            }
        }

        return latestReset is { } resetAt
            ? new ProviderRateLimitInfo(
                resetAt > now ? resetAt - now : null,
                resetAt)
            : default;
    }

    private static DateTimeOffset? ParseReset(string value, DateTimeOffset now)
    {
        string trimmed = value.Trim();
        if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out DateTimeOffset timestamp))
        {
            return timestamp.ToUniversalTime();
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
        {
            if (!double.IsFinite(number) || number < 0)
            {
                return null;
            }

            try
            {
                return number >= 1_000_000_000
                    ? DateTimeOffset.FromUnixTimeSeconds((long)number)
                    : now + TimeSpan.FromSeconds(number);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        return TryParseDuration(trimmed, out TimeSpan duration)
            ? now + duration
            : null;
    }

    private static bool TryParseDuration(string value, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        int index = 0;
        bool foundPart = false;
        while (index < value.Length)
        {
            int numberStart = index;
            while (index < value.Length &&
                (char.IsDigit(value[index]) || value[index] == '.'))
            {
                index++;
            }

            if (numberStart == index ||
                !double.TryParse(
                    value[numberStart..index],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double amount))
            {
                return false;
            }

            if (!double.IsFinite(amount) || amount < 0)
            {
                return false;
            }

            double milliseconds;
            try
            {
                if (value.AsSpan(index).StartsWith("ms", StringComparison.OrdinalIgnoreCase))
                {
                    milliseconds = amount;
                    index += 2;
                }
                else if (index < value.Length)
                {
                    milliseconds = char.ToLowerInvariant(value[index++]) switch
                    {
                        's' => TimeSpan.FromSeconds(amount).TotalMilliseconds,
                        'm' => TimeSpan.FromMinutes(amount).TotalMilliseconds,
                        'h' => TimeSpan.FromHours(amount).TotalMilliseconds,
                        'd' => TimeSpan.FromDays(amount).TotalMilliseconds,
                        _ => -1
                    };
                }
                else
                {
                    return false;
                }
            }
            catch (OverflowException)
            {
                return false;
            }

            if (milliseconds < 0)
            {
                return false;
            }

            try
            {
                duration += TimeSpan.FromMilliseconds(milliseconds);
            }
            catch (OverflowException)
            {
                return false;
            }
            foundPart = true;
        }

        return foundPart && duration >= TimeSpan.Zero;
    }
}
