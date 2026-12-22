using System.Globalization;
using System.Text.Json;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Reads the stream-json output of <c>claude -p "/usage"</c>. The local command makes no model call; its assistant line carries
/// <c>usage_report.rate_limits</c>:
/// <c>{"limits":[{"kind","group","percent","resets_at","scope","severity","is_active"}],"extra_usage":{...}}</c>.
/// </summary>
internal static class ClaudeCodeQuotaParser
{
    public static ProviderQuotaSnapshot Parse(string providerName, int? exitCode, string standardOutput, string standardError)
    {
        JsonElement? usageReport = null;
        JsonElement? result = null;
        string? apiKeySource = null;

        foreach (var rawLine in standardOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] != '{' || !QuotaJson.TryParse(line, out var message))
            {
                continue;
            }

            switch (QuotaJson.GetString(message, "type"))
            {
                case "system" when QuotaJson.GetString(message, "subtype") == "init":
                    apiKeySource = QuotaJson.GetString(message, "apiKeySource");
                    break;
                case "assistant" when QuotaJson.Get(message, "usage_report") is { } report:
                    usageReport = report;
                    break;
                case "result":
                    result = message;
                    break;
            }
        }

        var resultText = result is { } resultLine ? QuotaJson.GetString(resultLine, "result") : null;
        var isError = result is { } errorLine && QuotaJson.GetBool(errorLine, "is_error") == true;

        if (usageReport is { } usage && QuotaJson.Get(usage, "rate_limits") is { } rateLimits)
        {
            return FromRateLimits(providerName, rateLimits);
        }

        if (QuotaText.LooksSignedOut(resultText, standardError, isError ? standardOutput : null))
        {
            return QuotaText.Status(providerName, ProviderQuotaStatus.NotSignedIn, QuotaText.FirstLine(resultText, standardError));
        }

        if (!string.IsNullOrEmpty(apiKeySource) && !string.Equals(apiKeySource, "none", StringComparison.OrdinalIgnoreCase))
        {
            return QuotaText.Status(
                providerName,
                ProviderQuotaStatus.ManagedExternally,
                $"Claude Code uses an API key ({apiKeySource}), which is billed per token and has no plan limits.");
        }

        if (isError || exitCode is not 0)
        {
            return QuotaText.Status(
                providerName,
                ProviderQuotaStatus.Failed,
                QuotaText.FirstLine(resultText, standardError) ?? $"claude exited with code {exitCode}.");
        }

        return QuotaText.Status(
            providerName,
            ProviderQuotaStatus.Unsupported,
            QuotaText.FirstLine(resultText) is { } text
                ? $"claude /usage printed no rate limits: {text}"
                : "claude /usage printed no rate limits.");
    }

    /// <summary>
    /// Reads a <c>rate_limit_event</c> line that Claude Code prints during a real turn. It reports the window the turn was
    /// counted against, so a host that already runs turns can keep a snapshot without running <c>/usage</c>.
    /// </summary>
    /// <returns>The windows in the event, or <see langword="null" /> when the line is not such an event.</returns>
    public static IReadOnlyList<ProviderQuotaWindow>? TryParseRateLimitEvent(JsonElement message)
    {
        if (QuotaJson.GetString(message, "type") != "rate_limit_event" || QuotaJson.Get(message, "rate_limit_info") is not { } info)
        {
            return null;
        }

        var windows = new List<ProviderQuotaWindow>();
        foreach (var window in QuotaJson.Properties(info, "unifiedWindows"))
        {
            var utilization = QuotaJson.GetDouble(window.Value, "utilization");
            windows.Add(new ProviderQuotaWindow
            {
                Id = window.Name,
                Label = window.Name,
                WindowDuration = QuotaJson.ParseWindow(window.Name),
                UsedPercent = utilization is { } fraction ? QuotaJson.RoundPercent(fraction * 100d) : null,
                ResetsAt = QuotaJson.GetTime(window.Value, "resetsAt"),
                IsActive = true
            });
        }

        if (windows.Count == 0 && QuotaJson.GetString(info, "rateLimitType") is { } type)
        {
            var utilization = QuotaJson.GetDouble(info, "utilization");
            windows.Add(new ProviderQuotaWindow
            {
                Id = type,
                Label = type,
                WindowDuration = QuotaJson.ParseWindow(type),
                UsedPercent = utilization is { } fraction ? QuotaJson.RoundPercent(fraction * 100d) : null,
                ResetsAt = QuotaJson.GetTime(info, "resetsAt"),
                IsActive = true
            });
        }

        return windows;
    }

    /// <summary>
    /// Reads the Claude Code version from the <c>init</c> line, so the usage endpoint is asked with the CLI's own user agent.
    /// </summary>
    public static string? ReadCliVersion(string standardOutput)
    {
        foreach (var rawLine in standardOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length > 0
                && line[0] == '{'
                && QuotaJson.TryParse(line, out var message)
                && QuotaJson.GetString(message, "type") == "system"
                && QuotaJson.GetString(message, "subtype") == "init")
            {
                return QuotaJson.GetString(message, "claude_code_version");
            }
        }

        return null;
    }

    /// <summary>
    /// Adds the limit resets from the OAuth usage endpoint's <c>cedar_ember</c> block to the snapshot details:
    /// <c>{"eligible","at_limit","grants":[{"id","label","type","resets_total","resets_left","starts_at","ends_at","clears",
    /// "paused","usable_now","unavailable_reason"}],"cooldown_until","weekly_resets_at"}</c>. The keys follow Codex's
    /// <c>resetCredits.*</c> details.
    /// </summary>
    public static ProviderQuotaSnapshot WithResetCredits(ProviderQuotaSnapshot snapshot, string body)
    {
        if (!QuotaJson.TryParseObject(body, out var root))
        {
            return WithoutResetCredits(snapshot, "The usage endpoint answered with no JSON object.");
        }

        var details = new Dictionary<string, string>(snapshot.Details, StringComparer.Ordinal)
        {
            ["resetCredits.source"] = ClaudeOAuthUsageReader.Source
        };

        // An account outside the limit-reset programme gets a null block.
        if (QuotaJson.Get(root, "cedar_ember") is not { ValueKind: JsonValueKind.Object } resets)
        {
            details["resetCredits.status"] = "none";
            details["resetCredits.availableCount"] = "0";
            return snapshot with { Details = details };
        }

        details["resetCredits.status"] = "ok";
        CopyValue(details, resets, "eligible", "resetCredits.eligible");
        CopyValue(details, resets, "ineligible_reason", "resetCredits.ineligibleReason");
        CopyValue(details, resets, "at_limit", "resetCredits.atLimit");
        CopyValue(details, resets, "next_grant_id", "resetCredits.nextGrantId");
        CopyTime(details, resets, "cooldown_until", "resetCredits.cooldownUntil");
        CopyTime(details, resets, "weekly_resets_at", "resetCredits.weeklyResetsAt");

        long available = 0;
        var index = 0;
        foreach (var grant in QuotaJson.Array(resets, "grants"))
        {
            var prefix = $"resetCredits.{index++}.";
            CopyValue(details, grant, "id", prefix + "id");
            CopyValue(details, grant, "label", prefix + "title");
            CopyValue(details, grant, "type", prefix + "resetType");
            CopyValue(details, grant, "resets_total", prefix + "resetsTotal");
            CopyValue(details, grant, "resets_left", prefix + "resetsLeft");
            CopyValue(details, grant, "usable_now", prefix + "usableNow");
            CopyValue(details, grant, "paused", prefix + "paused");
            CopyValue(details, grant, "unavailable_reason", prefix + "unavailableReason");
            CopyTime(details, grant, "starts_at", prefix + "startsAt");
            CopyTime(details, grant, "ends_at", prefix + "expiresAt");

            var clears = QuotaJson.Array(grant, "clears")
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString())
                .ToArray();
            if (clears.Length > 0)
            {
                details[prefix + "clears"] = string.Join(',', clears);
            }

            var left = QuotaJson.GetLong(grant, "resets_left") ?? 0;
            available += Math.Max(0, left);
            details[prefix + "status"] = QuotaJson.GetBool(grant, "paused") == true
                ? "paused"
                : left <= 0
                    ? "used"
                    : QuotaJson.GetBool(grant, "usable_now") == false ? "unavailable" : "available";
        }

        details["resetCredits.availableCount"] = available.ToString(CultureInfo.InvariantCulture);
        return snapshot with { Details = details };
    }

    /// <summary>Records why the limit resets could not be read. The limits from <c>/usage</c> stay as they are.</summary>
    public static ProviderQuotaSnapshot WithoutResetCredits(ProviderQuotaSnapshot snapshot, string reason)
    {
        var details = new Dictionary<string, string>(snapshot.Details, StringComparer.Ordinal)
        {
            ["resetCredits.status"] = "unavailable",
            ["resetCredits.message"] = reason
        };
        return snapshot with { Details = details };
    }

    private static void CopyValue(Dictionary<string, string> details, JsonElement source, string name, string key)
    {
        if (QuotaJson.GetString(source, name) is { } value)
        {
            details[key] = value;
        }
    }

    private static void CopyTime(Dictionary<string, string> details, JsonElement source, string name, string key)
    {
        if (QuotaJson.GetTime(source, name) is { } time)
        {
            details[key] = time.ToString("O", CultureInfo.InvariantCulture);
        }
    }

    private static ProviderQuotaSnapshot FromRateLimits(string providerName, JsonElement rateLimits)
    {
        var windows = new List<ProviderQuotaWindow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var limit in QuotaJson.Array(rateLimits, "limits"))
        {
            var kind = QuotaJson.GetString(limit, "kind") ?? "limit";
            var group = QuotaJson.GetString(limit, "group");
            var scope = ScopeName(limit);
            var id = scope is null ? kind : $"{kind}.{scope}";
            for (var suffix = 2; !seen.Add(id); suffix++)
            {
                id = $"{(scope is null ? kind : $"{kind}.{scope}")}.{suffix}";
            }

            windows.Add(new ProviderQuotaWindow
            {
                Id = id,
                Label = Label(group ?? kind, scope),
                Group = group,
                WindowDuration = QuotaJson.ParseWindow(group ?? kind),
                UsedPercent = QuotaJson.GetDouble(limit, "percent") is { } percent ? QuotaJson.RoundPercent(percent) : null,
                ResetsAt = QuotaJson.GetTime(limit, "resets_at"),
                IsActive = QuotaJson.GetBool(limit, "is_active")
            });
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        if (QuotaJson.Get(rateLimits, "extra_usage") is { ValueKind: JsonValueKind.Object } extraUsage)
        {
            foreach (var property in extraUsage.EnumerateObject())
            {
                if (QuotaJson.GetString(extraUsage, property.Name) is { } value)
                {
                    details[$"extra_usage.{property.Name}"] = value;
                }
            }
        }

        return new ProviderQuotaSnapshot
        {
            ProviderName = providerName,
            Status = windows.Count > 0 ? ProviderQuotaStatus.Available : ProviderQuotaStatus.Unsupported,
            Windows = windows,
            Details = details,
            Message = windows.Count > 0 ? null : "claude /usage listed no limits."
        };
    }

    private static string? ScopeName(JsonElement limit)
    {
        if (QuotaJson.Get(limit, "scope") is not { ValueKind: JsonValueKind.Object } scope)
        {
            return null;
        }

        if (QuotaJson.Get(scope, "model") is { } model)
        {
            var name = model.ValueKind == JsonValueKind.Object
                ? QuotaJson.GetString(model, "display_name") ?? QuotaJson.GetString(model, "id")
                : QuotaJson.GetString(scope, "model");
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        if (QuotaJson.Get(scope, "surface") is { } surface)
        {
            var name = surface.ValueKind == JsonValueKind.Object
                ? QuotaJson.GetString(surface, "display_name") ?? QuotaJson.GetString(surface, "id")
                : QuotaJson.GetString(scope, "surface");
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        return null;
    }

    private static string Label(string group, string? scope)
    {
        var label = group switch
        {
            "session" => "Current session",
            "weekly" => "Current week",
            _ => group
        };
        return scope is null ? label : $"{label} ({scope})";
    }
}
