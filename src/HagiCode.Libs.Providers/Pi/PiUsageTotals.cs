using System.Text.Json;

namespace HagiCode.Libs.Providers.Pi;

/// <summary>
/// Sums the <c>usage</c> objects of the assistant messages of one Pi run. Pi reports usage per model call, so a run with
/// tool calls has several. A field that no message carried stays absent from the result (empty is not zero).
/// </summary>
internal sealed class PiUsageTotals
{
    private static readonly string[] CountFields = ["input", "output", "cacheRead", "cacheWrite", "reasoning", "totalTokens"];
    private static readonly string[] CostFields = ["input", "output", "cacheRead", "cacheWrite", "total"];

    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, decimal> _costs = new(StringComparer.Ordinal);

    /// <summary>Gets the number of usage objects added.</summary>
    public int Count { get; private set; }

    /// <summary>Gets the raw JSON of the usage object added last, or <see langword="null" />.</summary>
    public string? LastRaw { get; private set; }

    /// <summary>Adds one <c>usage</c> object. Anything that is not an object is ignored.</summary>
    public void Add(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        Count++;
        LastRaw = usage.GetRawText();

        foreach (var field in CountFields)
        {
            if (usage.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            {
                _counts[field] = _counts.GetValueOrDefault(field) + number;
            }
        }

        if (usage.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in CostFields)
            {
                if (cost.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
                {
                    _costs[field] = _costs.GetValueOrDefault(field) + number;
                }
            }
        }
    }

    /// <summary>Returns an independent copy.</summary>
    public PiUsageTotals Clone()
    {
        var copy = new PiUsageTotals { Count = Count, LastRaw = LastRaw };
        foreach (var (key, value) in _counts)
        {
            copy._counts[key] = value;
        }

        foreach (var (key, value) in _costs)
        {
            copy._costs[key] = value;
        }

        return copy;
    }

    /// <summary>Builds the summed usage object in Pi's own field names.</summary>
    public Dictionary<string, object?> ToPayload()
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in CountFields)
        {
            if (_counts.TryGetValue(field, out var value))
            {
                payload[field] = value;
            }
        }

        if (_costs.Count > 0)
        {
            var cost = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var field in CostFields)
            {
                if (_costs.TryGetValue(field, out var value))
                {
                    cost[field] = value;
                }
            }

            payload["cost"] = cost;
        }

        return payload;
    }
}
