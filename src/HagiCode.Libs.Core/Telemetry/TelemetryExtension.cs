namespace HagiCode.Libs.Core.Telemetry;

/// <summary>
/// Limits applied to namespaced extension entries. Violations are rejected, never truncated.
/// </summary>
/// <param name="MaxNamespaceLength">Maximum namespace length.</param>
/// <param name="MaxKeyLength">Maximum key length.</param>
/// <param name="MaxLabelLength">Maximum label value length.</param>
/// <param name="MaxEntriesPerSession">Maximum distinct entries per session.</param>
public sealed record TelemetryExtensionLimits(int MaxNamespaceLength = 64, int MaxKeyLength = 128, int MaxLabelLength = 64, int MaxEntriesPerSession = 64)
{
    /// <summary>Gets the default limits.</summary>
    public static TelemetryExtensionLimits Default { get; } = new();
}

/// <summary>
/// A namespaced key with an additive counter or a short label, written by another feature into the session record.
/// Exactly one of <see cref="Counter" /> and <see cref="Label" /> is set.
/// </summary>
/// <param name="Namespace">The owning feature namespace.</param>
/// <param name="Key">The key inside the namespace.</param>
/// <param name="Counter">An additive counter increment.</param>
/// <param name="Label">A short label value (a classification, never free text).</param>
public sealed record TelemetryExtension(string Namespace, string Key, long? Counter = null, string? Label = null)
{
    /// <summary>
    /// Checks the entry against the limits and the allowed character set (letters, digits, <c>.</c>, <c>_</c>, <c>-</c>, <c>:</c>, <c>/</c>).
    /// </summary>
    /// <param name="limits">The limits to apply.</param>
    /// <param name="reason">The rejection reason, without the offending value.</param>
    /// <returns><see langword="true" /> when the entry is acceptable.</returns>
    public bool TryValidate(TelemetryExtensionLimits limits, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (Counter.HasValue == (Label is not null))
        {
            reason = "exactly one of counter and label must be set";
            return false;
        }

        if (!IsValidToken(Namespace, limits.MaxNamespaceLength))
        {
            reason = "namespace is empty, too long or has disallowed characters";
            return false;
        }

        if (!IsValidToken(Key, limits.MaxKeyLength))
        {
            reason = "key is empty, too long or has disallowed characters";
            return false;
        }

        if (Label is not null && !IsValidToken(Label, limits.MaxLabelLength))
        {
            reason = "label is empty, too long or has disallowed characters";
            return false;
        }

        reason = null;
        return true;
    }

    private static bool IsValidToken(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maxLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            var ok = ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-' or ':' or '/';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}
