using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Tolerant readers for the JSON the CLIs print. A missing or mistyped property reads as <see langword="null" />, so a CLI
/// that adds or drops a field degrades one value instead of failing the probe.
/// </summary>
internal static partial class QuotaJson
{
    public static bool TryParse(string? text, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Parses the first JSON object in the text, skipping any banner a CLI prints before it.</summary>
    public static bool TryParseObject(string? text, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        return start >= 0
               && end > start
               && TryParse(text[start..(end + 1)], out root)
               && root.ValueKind == JsonValueKind.Object;
    }

    public static JsonElement? Get(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value
            : null;

    public static string? GetString(JsonElement element, string name)
        => Get(element, name) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => null
            }
            : null;

    public static double? GetDouble(JsonElement element, string name)
        => Get(element, name) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetDouble(out var number) => number,
                JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
                _ => null
            }
            : null;

    public static long? GetLong(JsonElement element, string name)
        => Get(element, name) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetInt64(out var number) => number,
                JsonValueKind.Number when value.TryGetDouble(out var number) => (long)number,
                JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => number,
                _ => null
            }
            : null;

    public static bool? GetBool(JsonElement element, string name)
        => Get(element, name) is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;

    /// <summary>Reads an ISO 8601 time, or a Unix time in seconds (or milliseconds, when the number is that large).</summary>
    public static DateTimeOffset? GetTime(JsonElement element, string name)
    {
        if (Get(element, name) is not { } value)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unix))
        {
            return FromUnix(unix);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                return parsed;
            }

            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out unix))
            {
                return FromUnix(unix);
            }
        }

        return null;
    }

    public static IEnumerable<JsonElement> Array(JsonElement element, string name)
        => Get(element, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];

    public static IEnumerable<JsonProperty> Properties(JsonElement element, string name)
        => Get(element, name) is { ValueKind: JsonValueKind.Object } value ? value.EnumerateObject() : [];

    /// <summary>
    /// Reads a window name such as <c>5h</c>, <c>weekly</c>, <c>7d</c>, <c>30m</c> or <c>five_hour</c> as a duration.
    /// </summary>
    public static TimeSpan? ParseWindow(string? window)
    {
        if (string.IsNullOrWhiteSpace(window))
        {
            return null;
        }

        var normalized = window.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "five_hour" or "five-hour" or "fivehour" or "session":
                return TimeSpan.FromHours(5);
            case "daily" or "day" or "one_day":
                return TimeSpan.FromDays(1);
            case "weekly" or "week" or "seven_day" or "seven-day":
                return TimeSpan.FromDays(7);
        }

        var match = WindowPattern().Match(normalized);
        if (!match.Success || !int.TryParse(match.Groups["count"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
        {
            return null;
        }

        return match.Groups["unit"].Value switch
        {
            "m" or "min" or "mins" or "minute" or "minutes" => TimeSpan.FromMinutes(count),
            "h" or "hr" or "hrs" or "hour" or "hours" => TimeSpan.FromHours(count),
            "d" or "day" or "days" => TimeSpan.FromDays(count),
            "w" or "week" or "weeks" => TimeSpan.FromDays(7 * count),
            _ => null
        };
    }

    public static double RoundPercent(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    private static DateTimeOffset FromUnix(long value)
        => value > 100_000_000_000
            ? DateTimeOffset.FromUnixTimeMilliseconds(value)
            : DateTimeOffset.FromUnixTimeSeconds(value);

    [GeneratedRegex(@"^(?<count>\d+)\s*(?<unit>[a-z]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex WindowPattern();
}
