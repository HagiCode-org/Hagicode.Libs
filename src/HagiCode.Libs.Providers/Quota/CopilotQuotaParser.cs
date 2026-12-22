using System.Globalization;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// One entry of the Copilot CLI's <c>account.getQuota</c> reply, copied out of the SDK type so the parser does not depend on
/// the SDK's experimental API.
/// </summary>
/// <param name="Id">The quota name, such as <c>premium_interactions</c>, <c>chat</c> or <c>completions</c>.</param>
/// <param name="EntitlementRequests">The allowance in requests; -1 when unlimited.</param>
/// <param name="UsedRequests">The requests used in this period.</param>
/// <param name="RemainingPercentage">The share still available, from 0 to 100.</param>
/// <param name="IsUnlimited">Whether the allowance is unlimited.</param>
/// <param name="Overage">The requests used beyond the allowance.</param>
/// <param name="OverageAllowedWithExhaustedQuota">Whether paid overage continues once the allowance is used up.</param>
/// <param name="ResetDate">When the allowance resets.</param>
internal sealed record CopilotQuotaEntry(
    string Id,
    long EntitlementRequests,
    long UsedRequests,
    double RemainingPercentage,
    bool IsUnlimited,
    double Overage,
    bool OverageAllowedWithExhaustedQuota,
    DateTimeOffset? ResetDate);

/// <summary>
/// Turns the Copilot CLI's quota entries into a snapshot.
/// </summary>
internal static class CopilotQuotaParser
{
    public static ProviderQuotaSnapshot Parse(string providerName, IReadOnlyList<CopilotQuotaEntry> entries)
    {
        var windows = new List<ProviderQuotaWindow>();
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries.OrderBy(static entry => entry.Id, StringComparer.Ordinal))
        {
            var unlimited = entry.IsUnlimited || entry.EntitlementRequests < 0;
            windows.Add(new ProviderQuotaWindow
            {
                Id = entry.Id,
                Label = Label(entry.Id),
                UsedPercent = unlimited ? null : QuotaJson.RoundPercent(Math.Clamp(100d - entry.RemainingPercentage, 0d, 100d)),
                ResetsAt = entry.ResetDate,
                Used = entry.UsedRequests,
                Limit = unlimited ? null : entry.EntitlementRequests,
                IsUnlimited = unlimited
            });

            if (entry.Overage > 0)
            {
                details[$"{entry.Id}.overage"] = entry.Overage.ToString(CultureInfo.InvariantCulture);
            }

            if (!unlimited)
            {
                details[$"{entry.Id}.overageAllowed"] = entry.OverageAllowedWithExhaustedQuota ? "true" : "false";
            }
        }

        return new ProviderQuotaSnapshot
        {
            ProviderName = providerName,
            Status = windows.Count > 0 ? ProviderQuotaStatus.Available : ProviderQuotaStatus.Unsupported,
            Windows = windows,
            Details = details,
            Message = windows.Count > 0 ? null : "copilot account.getQuota returned no quota."
        };
    }

    private static string Label(string id)
        => id switch
        {
            "premium_interactions" => "Premium requests",
            "chat" => "Chat",
            "completions" => "Completions",
            _ => id
        };
}
