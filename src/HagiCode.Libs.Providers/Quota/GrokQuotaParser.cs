using System.Globalization;
using System.Text.Json;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Reads the output of <c>grok usage --json</c>:
/// <c>{"status":"ok","plan":"Plus","period":"weekly","usedPercent":0.0,"resetsAt":"...","payAsYouGo":{"mode":...,"usedCents":0},"partialFailure":null}</c>.
/// On a custom model endpoint it prints <c>{"status":"modelEndpoint"}</c>, because the endpoint meters its own turns.
/// </summary>
internal static class GrokQuotaParser
{
    private const string ManagedByTeamMarker = "managed by your team";
    private const string UnavailableHereMarker = "can't show your plan's usage here";

    public static ProviderQuotaSnapshot Parse(string providerName, int? exitCode, string standardOutput, string standardError)
    {
        if (!QuotaJson.TryParseObject(standardOutput, out var root))
        {
            return Unparsed(providerName, exitCode, standardOutput, standardError);
        }

        var status = QuotaJson.GetString(root, "status");
        if (string.Equals(status, "modelEndpoint", StringComparison.OrdinalIgnoreCase))
        {
            return QuotaText.Status(
                providerName,
                ProviderQuotaStatus.ManagedExternally,
                "The default grok model is a custom model endpoint, which meters its own usage.");
        }

        if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
        {
            var message = QuotaJson.GetString(root, "message") ?? QuotaJson.GetString(root, "error") ?? $"grok usage reported status '{status}'.";
            var outcome = QuotaText.LooksSignedOut(message, standardError)
                ? ProviderQuotaStatus.NotSignedIn
                : status is not null && (status.Contains("team", StringComparison.OrdinalIgnoreCase) || message.Contains(ManagedByTeamMarker, StringComparison.OrdinalIgnoreCase))
                    ? ProviderQuotaStatus.ManagedExternally
                    : ProviderQuotaStatus.Unsupported;
            return QuotaText.Status(providerName, outcome, message);
        }

        var period = QuotaJson.GetString(root, "period");
        var windows = new List<ProviderQuotaWindow>
        {
            new()
            {
                Id = string.IsNullOrWhiteSpace(period) ? "usage" : period,
                Label = "Plan usage",
                WindowDuration = QuotaJson.ParseWindow(period),
                UsedPercent = QuotaJson.GetDouble(root, "usedPercent") is { } used ? QuotaJson.RoundPercent(used) : null,
                ResetsAt = QuotaJson.GetTime(root, "resetsAt")
            }
        };

        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(period))
        {
            details["period"] = period;
        }

        if (QuotaJson.Get(root, "payAsYouGo") is { ValueKind: JsonValueKind.Object } payAsYouGo)
        {
            foreach (var property in payAsYouGo.EnumerateObject())
            {
                if (QuotaJson.GetString(payAsYouGo, property.Name) is { } value)
                {
                    details[$"payAsYouGo.{property.Name}"] = value;
                }
            }
        }

        string? partialFailure = null;
        if (QuotaJson.Get(root, "partialFailure") is { } failure)
        {
            partialFailure = failure.ValueKind == JsonValueKind.String ? failure.GetString() : failure.GetRawText();
            details["partialFailure"] = partialFailure ?? string.Empty;
        }

        return new ProviderQuotaSnapshot
        {
            ProviderName = providerName,
            Status = ProviderQuotaStatus.Available,
            Plan = QuotaJson.GetString(root, "plan"),
            Windows = windows,
            Details = details,
            Message = partialFailure is null ? null : string.Create(CultureInfo.InvariantCulture, $"grok usage reported a partial failure: {partialFailure}")
        };
    }

    private static ProviderQuotaSnapshot Unparsed(string providerName, int? exitCode, string standardOutput, string standardError)
    {
        var message = QuotaText.FirstLine(standardError, standardOutput) ?? $"grok usage exited with code {exitCode} and printed no JSON.";
        ProviderQuotaStatus status;
        if (QuotaText.LooksSignedOut(standardOutput, standardError))
        {
            status = ProviderQuotaStatus.NotSignedIn;
        }
        else if (standardOutput.Contains(ManagedByTeamMarker, StringComparison.OrdinalIgnoreCase)
                 || standardError.Contains(ManagedByTeamMarker, StringComparison.OrdinalIgnoreCase))
        {
            status = ProviderQuotaStatus.ManagedExternally;
        }
        else if (standardError.Contains(UnavailableHereMarker, StringComparison.OrdinalIgnoreCase) || exitCode is 0)
        {
            status = ProviderQuotaStatus.Unsupported;
        }
        else
        {
            status = ProviderQuotaStatus.Failed;
        }

        return QuotaText.Status(providerName, status, message);
    }
}
