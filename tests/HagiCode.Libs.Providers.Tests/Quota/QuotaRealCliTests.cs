using System.Globalization;
using HagiCode.Libs.Providers.Quota;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests.Quota;

/// <summary>
/// Runs each quota probe against the CLI installed on this machine. Opt in with <c>HAGICODE_REAL_CLI_TESTS=1</c>; a CLI that
/// is not installed reports Ignored. The probes read quota only: no model call is made.
/// </summary>
public sealed class QuotaRealCliTests
{
    private const string RealCliTestsEnvironmentVariable = "HAGICODE_REAL_CLI_TESTS";

    [TestCase("claude-code")]
    [TestCase("codex")]
    [TestCase("copilot")]
    [TestCase("grok")]
    [TestCase("antigravity")]
    [Category("RealCli")]
    [Category("External")]
    public async Task Real_cli_reports_a_readable_quota(string providerName)
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        await using var services = new ServiceCollection().AddHagiCodeLibs().BuildServiceProvider();
        var quota = services.GetRequiredService<ProviderQuotaService>();

        var snapshot = await quota.ProbeAsync(providerName).ShouldNotBeNull();

        if (snapshot.Status == ProviderQuotaStatus.ExecutableNotFound)
        {
            Assert.Ignore($"{providerName} is not installed: {snapshot.Message}");
        }

        snapshot.Status.ShouldBeOneOf(
            [ProviderQuotaStatus.Available, ProviderQuotaStatus.NotSignedIn, ProviderQuotaStatus.ManagedExternally],
            $"{providerName}: {snapshot.Status} {snapshot.Message}");
        if (snapshot.IsAvailable)
        {
            snapshot.Windows.ShouldNotBeEmpty();
            snapshot.Windows.ShouldAllBe(window => window.IsUnlimited || (window.UsedPercent >= 0 && window.UsedPercent <= 100));
            snapshot.Windows.Where(static window => !window.IsUnlimited).ShouldAllBe(window => window.ResetsAt != null);
            if (providerName == "claude-code")
            {
                // The limit resets come from the OAuth usage endpoint; a skipped read must say why.
                snapshot.Details.ShouldContainKey("resetCredits.status");
                if (snapshot.Details["resetCredits.status"] == "unavailable")
                {
                    snapshot.Details.ShouldContainKey("resetCredits.message");
                }
                else
                {
                    long.Parse(snapshot.Details["resetCredits.availableCount"], CultureInfo.InvariantCulture).ShouldBeGreaterThanOrEqualTo(0);
                }
            }
        }
    }
}
