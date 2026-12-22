using System.Text.Json;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Reads the output of <c>agy usage --json</c>:
/// <c>{"status":"SUCCESS","command":{"data":{"groups":[{"name":...,"buckets":[{"id","name","window","remaining_fraction","reset_time"}]}]}}}</c>.
/// </summary>
internal static class AntigravityQuotaParser
{
    public static ProviderQuotaSnapshot Parse(string providerName, int? exitCode, string standardOutput, string standardError)
    {
        if (!QuotaJson.TryParseObject(standardOutput, out var root))
        {
            return Unparsed(providerName, exitCode, standardOutput, standardError);
        }

        var status = QuotaJson.GetString(root, "status");
        if (!string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
        {
            var message = QuotaJson.GetString(root, "error")
                          ?? QuotaJson.GetString(root, "message")
                          ?? QuotaText.FirstLine(QuotaJson.GetString(root, "response"), standardError)
                          ?? $"agy usage reported status '{status}'.";
            return QuotaText.Status(
                providerName,
                QuotaText.LooksSignedOut(message, standardOutput, standardError) ? ProviderQuotaStatus.NotSignedIn : ProviderQuotaStatus.Failed,
                message);
        }

        var data = QuotaJson.Get(root, "command") is { } command ? QuotaJson.Get(command, "data") : null;
        if (data is null)
        {
            return QuotaText.Status(providerName, ProviderQuotaStatus.Unsupported, "agy usage --json returned no command.data.");
        }

        var windows = new List<ProviderQuotaWindow>();
        foreach (var group in QuotaJson.Array(data.Value, "groups"))
        {
            var groupName = QuotaJson.GetString(group, "name");
            foreach (var bucket in QuotaJson.Array(group, "buckets"))
            {
                var id = QuotaJson.GetString(bucket, "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                var remaining = QuotaJson.GetDouble(bucket, "remaining_fraction");
                windows.Add(new ProviderQuotaWindow
                {
                    Id = id,
                    Label = QuotaJson.GetString(bucket, "name"),
                    Group = groupName,
                    WindowDuration = QuotaJson.ParseWindow(QuotaJson.GetString(bucket, "window")),
                    UsedPercent = remaining is { } fraction ? QuotaJson.RoundPercent((1d - Math.Clamp(fraction, 0d, 1d)) * 100d) : null,
                    ResetsAt = QuotaJson.GetTime(bucket, "reset_time")
                });
            }
        }

        return new ProviderQuotaSnapshot
        {
            ProviderName = providerName,
            Status = windows.Count > 0 ? ProviderQuotaStatus.Available : ProviderQuotaStatus.Unsupported,
            Windows = windows,
            Message = windows.Count > 0 ? null : "agy usage --json listed no usage buckets."
        };
    }

    private static ProviderQuotaSnapshot Unparsed(string providerName, int? exitCode, string standardOutput, string standardError)
    {
        var message = QuotaText.FirstLine(standardError, standardOutput) ?? $"agy usage exited with code {exitCode} and printed no JSON.";
        var status = QuotaText.LooksSignedOut(standardOutput, standardError)
            ? ProviderQuotaStatus.NotSignedIn
            : exitCode is 0 ? ProviderQuotaStatus.Unsupported : ProviderQuotaStatus.Failed;
        return QuotaText.Status(providerName, status, message);
    }
}
