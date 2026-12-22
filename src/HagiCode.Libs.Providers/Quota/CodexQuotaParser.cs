using System.Globalization;
using System.Text.Json;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Reads the replies of the codex app-server's <c>account/read</c> and <c>account/rateLimits/read</c> requests. A rate-limit
/// snapshot has a <c>primary</c> and a <c>secondary</c> window, each <c>{usedPercent, windowDurationMins, resetsAt}</c>.
/// </summary>
internal static class CodexQuotaParser
{
    /// <summary>
    /// Reads the <c>account/read</c> reply. Returns a final snapshot when the account has no plan limits to read, or
    /// <see langword="null" /> when the rate limits should be read next.
    /// </summary>
    public static ProviderQuotaSnapshot? CheckAccount(string providerName, JsonElement accountReply)
    {
        if (QuotaJson.Get(accountReply, "account") is not { ValueKind: JsonValueKind.Object } account)
        {
            return QuotaText.Status(providerName, ProviderQuotaStatus.NotSignedIn, "codex has no signed-in account. Run `codex login`.");
        }

        var type = QuotaJson.GetString(account, "type");
        if (string.Equals(type, "apiKey", StringComparison.OrdinalIgnoreCase))
        {
            return QuotaText.Status(
                providerName,
                ProviderQuotaStatus.ManagedExternally,
                "codex signs in with an API key, which is billed per token and has no plan limits.");
        }

        return null;
    }

    public static ProviderQuotaSnapshot Parse(string providerName, JsonElement? accountReply, JsonElement rateLimitsReply)
    {
        var windows = new List<ProviderQuotaWindow>();
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        string? plan = null;

        var snapshots = QuotaJson.Properties(rateLimitsReply, "rateLimitsByLimitId")
            .Where(static property => property.Value.ValueKind == JsonValueKind.Object)
            .Select(static property => (Id: property.Name, Snapshot: property.Value))
            .ToList();
        if (snapshots.Count == 0 && QuotaJson.Get(rateLimitsReply, "rateLimits") is { ValueKind: JsonValueKind.Object } single)
        {
            snapshots.Add((QuotaJson.GetString(single, "limitId") ?? "codex", single));
        }

        foreach (var (limitId, snapshot) in snapshots)
        {
            var limitName = QuotaJson.GetString(snapshot, "limitName");
            plan ??= QuotaJson.GetString(snapshot, "planType");
            AddWindow(windows, limitId, limitName, "primary", snapshot);
            AddWindow(windows, limitId, limitName, "secondary", snapshot);

            var prefix = snapshots.Count == 1 ? string.Empty : $"{limitId}.";
            if (QuotaJson.Get(snapshot, "credits") is { ValueKind: JsonValueKind.Object } credits)
            {
                CopyScalars(credits, $"{prefix}credits.", details);
            }

            foreach (var name in (string[])["rateLimitReachedType", "spendControlReached", "individualLimit"])
            {
                if (QuotaJson.Get(snapshot, name) is { } value && value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                {
                    details[$"{prefix}{name}"] = QuotaJson.GetString(snapshot, name)!;
                }
            }
        }

        if (QuotaJson.GetBool(rateLimitsReply, "ordinaryUsageAllowed") is { } allowed)
        {
            details["ordinaryUsageAllowed"] = allowed ? "true" : "false";
        }

        if (QuotaJson.Get(rateLimitsReply, "rateLimitResetCredits") is { ValueKind: JsonValueKind.Object } resetCredits)
        {
            if (QuotaJson.GetLong(resetCredits, "availableCount") is { } count)
            {
                details["resetCredits.availableCount"] = count.ToString(CultureInfo.InvariantCulture);
            }

            var index = 0;
            foreach (var credit in QuotaJson.Array(resetCredits, "credits"))
            {
                var prefix = $"resetCredits.{index++}.";
                foreach (var name in (string[])["title", "status", "resetType"])
                {
                    if (QuotaJson.GetString(credit, name) is { } value)
                    {
                        details[prefix + name] = value;
                    }
                }

                if (QuotaJson.GetTime(credit, "expiresAt") is { } expiresAt)
                {
                    details[prefix + "expiresAt"] = expiresAt.ToString("O", CultureInfo.InvariantCulture);
                }
            }
        }

        if (plan is null && accountReply is { } reply && QuotaJson.Get(reply, "account") is { } account)
        {
            plan = QuotaJson.GetString(account, "planType");
        }

        return new ProviderQuotaSnapshot
        {
            ProviderName = providerName,
            Status = windows.Count > 0 ? ProviderQuotaStatus.Available : ProviderQuotaStatus.Unsupported,
            Plan = plan,
            Windows = windows,
            Details = details,
            Message = windows.Count > 0 ? null : "codex account/rateLimits/read returned no rate-limit windows."
        };
    }

    private static void AddWindow(List<ProviderQuotaWindow> windows, string limitId, string? limitName, string slot, JsonElement snapshot)
    {
        if (QuotaJson.Get(snapshot, slot) is not { ValueKind: JsonValueKind.Object } window)
        {
            return;
        }

        var minutes = QuotaJson.GetLong(window, "windowDurationMins");
        var duration = minutes is > 0 ? TimeSpan.FromMinutes(minutes.Value) : (TimeSpan?)null;
        windows.Add(new ProviderQuotaWindow
        {
            Id = $"{limitId}.{slot}",
            Label = Label(limitName ?? limitId, duration),
            Group = limitId,
            WindowDuration = duration,
            UsedPercent = QuotaJson.GetDouble(window, "usedPercent") is { } used ? QuotaJson.RoundPercent(used) : null,
            ResetsAt = QuotaJson.GetTime(window, "resetsAt")
        });
    }

    private static string Label(string name, TimeSpan? duration)
        => duration switch
        {
            null => name,
            { TotalDays: >= 1 } value when value.TotalDays % 1 == 0 => string.Create(CultureInfo.InvariantCulture, $"{name} ({value.TotalDays:0}d)"),
            { TotalHours: >= 1 } value when value.TotalHours % 1 == 0 => string.Create(CultureInfo.InvariantCulture, $"{name} ({value.TotalHours:0}h)"),
            { } value => string.Create(CultureInfo.InvariantCulture, $"{name} ({value.TotalMinutes:0}m)")
        };

    private static void CopyScalars(JsonElement source, string prefix, Dictionary<string, string> details)
    {
        foreach (var property in source.EnumerateObject())
        {
            if (QuotaJson.GetString(source, property.Name) is { } value)
            {
                details[prefix + property.Name] = value;
            }
        }
    }
}
