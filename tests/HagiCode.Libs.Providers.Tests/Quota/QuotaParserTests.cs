using System.Text.Json;
using HagiCode.Libs.Providers.Quota;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests.Quota;

/// <summary>
/// Reads the quota output of each CLI. The samples are the shapes captured from claude 2.1.354, codex 0.179.0,
/// copilot 1.0.129, grok 2.0.25 and agy on 2026-12-22, with account identifiers removed.
/// </summary>
public sealed class QuotaParserTests
{
    [Test]
    public void Antigravity_buckets_become_windows_with_used_percent()
    {
        const string output = """
            {"status":"SUCCESS","command":{"name":"usage","data":{"description":"Usage","groups":[{"name":"Gemini Models","description":"d","buckets":[
              {"id":"gemini-weekly","name":"Weekly Limit Remaining","description":"d","window":"weekly","remaining_fraction":0.5567,"reset_time":"2026-12-27T05:24:40Z"},
              {"id":"gemini-5h","name":"Five Hour Limit Remaining","description":"d","window":"5h","remaining_fraction":1,"reset_time":"2026-12-23T03:33:31Z"}]}]}},
             "response":"Gemini Models\tWeekly\t55%"}
            """;

        var snapshot = AntigravityQuotaParser.Parse("antigravity", 0, output, string.Empty);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        snapshot.Windows.Count.ShouldBe(2);
        var weekly = snapshot.Windows[0];
        weekly.Id.ShouldBe("gemini-weekly");
        weekly.Label.ShouldBe("Weekly Limit Remaining");
        weekly.Group.ShouldBe("Gemini Models");
        weekly.WindowDuration.ShouldBe(TimeSpan.FromDays(7));
        weekly.UsedPercent.ShouldBe(44.33);
        weekly.RemainingPercent.ShouldBe(55.67);
        weekly.ResetsAt.ShouldBe(new DateTimeOffset(2026, 12, 27, 5, 24, 40, TimeSpan.Zero));
        snapshot.Windows[1].WindowDuration.ShouldBe(TimeSpan.FromHours(5));
        snapshot.Windows[1].UsedPercent.ShouldBe(0);
    }

    [Test]
    public void Antigravity_error_status_that_asks_for_sign_in_is_not_signed_in()
    {
        var snapshot = AntigravityQuotaParser.Parse(
            "antigravity",
            1,
            """{"status":"ERROR","error":"Not signed in. Run agy login first."}""",
            string.Empty);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.NotSignedIn);
        snapshot.Message.ShouldBe("Not signed in. Run agy login first.");
    }

    [Test]
    public void Antigravity_text_without_json_is_a_failure_with_the_first_error_line()
    {
        var snapshot = AntigravityQuotaParser.Parse("antigravity", 2, "", "boom\nstack");

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Failed);
        snapshot.Message.ShouldBe("boom");
    }

    [Test]
    public void Grok_ok_reports_plan_window_and_pay_as_you_go()
    {
        const string output = """
            {"status":"ok","plan":"Plus","period":"weekly","usedPercent":12.5,"resetsAt":"2026-12-29T17:34:40Z","payAsYouGo":{"mode":"unlimited","usedCents":0},"partialFailure":null}
            """;

        var snapshot = GrokQuotaParser.Parse("grok", 0, output, string.Empty);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        snapshot.Plan.ShouldBe("Plus");
        var window = snapshot.Windows.ShouldHaveSingleItem();
        window.Id.ShouldBe("weekly");
        window.WindowDuration.ShouldBe(TimeSpan.FromDays(7));
        window.UsedPercent.ShouldBe(12.5);
        window.ResetsAt.ShouldBe(new DateTimeOffset(2026, 12, 29, 17, 34, 40, TimeSpan.Zero));
        snapshot.Details["payAsYouGo.mode"].ShouldBe("unlimited");
        snapshot.Details["payAsYouGo.usedCents"].ShouldBe("0");
        snapshot.Message.ShouldBeNull();
    }

    [Test]
    public void Grok_on_a_custom_model_endpoint_is_managed_externally()
    {
        var snapshot = GrokQuotaParser.Parse("grok", 0, """{"status":"modelEndpoint"}""", string.Empty);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.ManagedExternally);
        snapshot.Windows.ShouldBeEmpty();
    }

    [Test]
    public void Grok_team_text_is_managed_externally()
    {
        var snapshot = GrokQuotaParser.Parse("grok", 0, "Usage limits are managed by your team.", string.Empty);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.ManagedExternally);
    }

    [TestCase("Error: not logged in. Run `grok login`.", ProviderQuotaStatus.NotSignedIn)]
    [TestCase("Error: `grok usage` can't show your plan's usage here yet.", ProviderQuotaStatus.Unsupported)]
    [TestCase("Error: connection reset", ProviderQuotaStatus.Failed)]
    public void Grok_errors_on_standard_error_are_classified(string standardError, ProviderQuotaStatus expected)
    {
        var snapshot = GrokQuotaParser.Parse("grok", 1, string.Empty, standardError);

        snapshot.Status.ShouldBe(expected);
        snapshot.Message.ShouldBe(standardError);
    }

    [Test]
    public void Claude_usage_report_limits_become_windows()
    {
        var output = string.Join('\n',
            """{"type":"system","subtype":"hook_started","hook_name":"x"}""",
            """{"type":"system","subtype":"init","apiKeySource":"none","claude_code_version":"2.1.354"}""",
            """{"type":"assistant","local_command_run":{"command":"usage","args":""},"message":{"role":"assistant"},"usage_report":{"session":{"total_cost_usd":0},"rate_limits":{"limits":[{"kind":"session","group":"session","percent":34,"resets_at":"2026-12-23T01:50:00+00:00","scope":null,"severity":"normal","is_active":true},{"kind":"weekly_scoped","group":"weekly","percent":0,"resets_at":"2026-12-28T01:00:00+00:00","scope":{"model":null,"surface":{"display_name":"Cowork"}},"severity":"normal","is_active":false}],"extra_usage":{"is_enabled":false,"monthly_limit":null,"used_credits":null,"utilization":null,"currency":null}}}}""",
            """{"type":"result","subtype":"success","is_error":false,"num_turns":0,"total_cost_usd":0,"local_command":"usage","result":"You are currently using your subscription"}""");

        var snapshot = ClaudeCodeQuotaParser.Parse("claude-code", 0, output, string.Empty);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        snapshot.Windows.Count.ShouldBe(2);
        var session = snapshot.Windows[0];
        session.Id.ShouldBe("session");
        session.Label.ShouldBe("Current session");
        session.WindowDuration.ShouldBe(TimeSpan.FromHours(5));
        session.UsedPercent.ShouldBe(34);
        session.ResetsAt.ShouldBe(new DateTimeOffset(2026, 12, 23, 1, 50, 0, TimeSpan.Zero));
        session.IsActive.ShouldBe(true);
        var cowork = snapshot.Windows[1];
        cowork.Id.ShouldBe("weekly_scoped.Cowork");
        cowork.Label.ShouldBe("Current week (Cowork)");
        cowork.WindowDuration.ShouldBe(TimeSpan.FromDays(7));
        cowork.IsActive.ShouldBe(false);
        snapshot.Details["extra_usage.is_enabled"].ShouldBe("false");
        snapshot.Details.ShouldNotContainKey("extra_usage.monthly_limit");
    }

    [Test]
    public void Claude_not_logged_in_result_is_not_signed_in()
    {
        var output = """{"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login"}""";

        var snapshot = ClaudeCodeQuotaParser.Parse("claude-code", 1, output, string.Empty);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.NotSignedIn);
        snapshot.Message.ShouldBe("Not logged in · Please run /login");
    }

    [Test]
    public void Claude_with_an_api_key_and_no_report_is_managed_externally()
    {
        var output = string.Join('\n',
            """{"type":"system","subtype":"init","apiKeySource":"ANTHROPIC_API_KEY"}""",
            """{"type":"result","subtype":"success","is_error":false,"result":"You are using an API key"}""");

        var snapshot = ClaudeCodeQuotaParser.Parse("claude-code", 0, output, string.Empty);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.ManagedExternally);
    }

    [Test]
    public void Claude_rate_limit_event_reports_its_unified_windows()
    {
        const string line = """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1797990600,"rateLimitType":"five_hour","unifiedWindows":{"five_hour":{"utilization":0.22,"resetsAt":1797990600,"status":"allowed"}}}}""";

        ClaudeCodeRateLimitEvents.TryParse(line, out var windows).ShouldBeTrue();

        var window = windows.ShouldHaveSingleItem();
        window.Id.ShouldBe("five_hour");
        window.WindowDuration.ShouldBe(TimeSpan.FromHours(5));
        window.UsedPercent.ShouldBe(22);
        window.ResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1797990600));
        ClaudeCodeRateLimitEvents.TryParse("""{"type":"assistant"}""", out _).ShouldBeFalse();
        ClaudeCodeRateLimitEvents.TryParse("not json", out _).ShouldBeFalse();
    }

    [Test]
    public void Codex_account_without_sign_in_is_not_signed_in()
    {
        var snapshot = CodexQuotaParser.CheckAccount("codex", Json("""{"account":null,"requiresOpenaiAuth":true}"""));

        snapshot.ShouldNotBeNull().Status.ShouldBe(ProviderQuotaStatus.NotSignedIn);
    }

    [Test]
    public void Codex_api_key_account_is_managed_externally()
    {
        var snapshot = CodexQuotaParser.CheckAccount("codex", Json("""{"account":{"type":"apiKey"}}"""));

        snapshot.ShouldNotBeNull().Status.ShouldBe(ProviderQuotaStatus.ManagedExternally);
    }

    [Test]
    public void Codex_chatgpt_account_goes_on_to_the_rate_limits()
    {
        CodexQuotaParser.CheckAccount("codex", Json("""{"account":{"type":"chatgpt","planType":"plus"}}""")).ShouldBeNull();
    }

    [Test]
    public void Codex_rate_limits_become_primary_and_secondary_windows()
    {
        var rateLimits = Json("""
            {"ordinaryUsageAllowed":true,
             "rateLimits":{"limitId":"codex","limitName":null,"primary":{"usedPercent":2,"windowDurationMins":300,"resetsAt":1797993920},"secondary":{"usedPercent":90,"windowDurationMins":10080,"resetsAt":1798321986},"credits":{"hasCredits":false,"unlimited":false,"balance":"0"},"individualLimit":null,"spendControlReached":false,"planType":"plus","rateLimitReachedType":null},
             "rateLimitsByLimitId":{"codex":{"limitId":"codex","limitName":null,"primary":{"usedPercent":2,"windowDurationMins":300,"resetsAt":1797993920},"secondary":{"usedPercent":90,"windowDurationMins":10080,"resetsAt":1798321986},"credits":{"hasCredits":false,"unlimited":false,"balance":"0"},"spendControlReached":false,"planType":"plus"}},
             "rateLimitResetCredits":{"availableCount":1,"credits":[{"id":"x","resetType":"codexRateLimits","status":"available","grantedAt":1797660559,"expiresAt":1798265359,"title":"Full reset (Weekly + 5 hr)","description":"d"}]}}
            """);

        var snapshot = CodexQuotaParser.Parse("codex", Json("""{"account":{"type":"chatgpt","planType":"plus"}}"""), rateLimits);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        snapshot.Plan.ShouldBe("plus");
        snapshot.Windows.Select(static window => window.Id).ShouldBe(["codex.primary", "codex.secondary"]);
        var primary = snapshot.Windows[0];
        primary.Label.ShouldBe("codex (5h)");
        primary.WindowDuration.ShouldBe(TimeSpan.FromHours(5));
        primary.UsedPercent.ShouldBe(2);
        primary.ResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1797993920));
        snapshot.Windows[1].Label.ShouldBe("codex (7d)");
        snapshot.Windows[1].RemainingPercent.ShouldBe(10);
        snapshot.Details["credits.balance"].ShouldBe("0");
        snapshot.Details["spendControlReached"].ShouldBe("false");
        snapshot.Details["ordinaryUsageAllowed"].ShouldBe("true");
        snapshot.Details["resetCredits.availableCount"].ShouldBe("1");
        snapshot.Details["resetCredits.0.title"].ShouldBe("Full reset (Weekly + 5 hr)");
        snapshot.Details["resetCredits.0.expiresAt"].ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1798265359).ToString("O"));
    }

    [Test]
    public void Codex_without_limits_by_id_falls_back_to_the_single_snapshot()
    {
        var rateLimits = Json("""{"rateLimits":{"limitId":"codex","primary":{"usedPercent":5,"windowDurationMins":300,"resetsAt":1797993920},"secondary":null}}""");

        var snapshot = CodexQuotaParser.Parse("codex", null, rateLimits);

        snapshot.Windows.ShouldHaveSingleItem().Id.ShouldBe("codex.primary");
    }

    [Test]
    public void Copilot_entries_report_counted_and_unlimited_allowances()
    {
        var reset = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        CopilotQuotaEntry[] entries =
        [
            new("premium_interactions", 20000, 10440, 47.8, false, 0, false, reset),
            new("chat", -1, 0, 100, true, 0, false, null)
        ];

        var snapshot = CopilotQuotaParser.Parse("copilot", entries);

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        snapshot.Windows.Select(static window => window.Id).ShouldBe(["chat", "premium_interactions"]);
        var chat = snapshot.Windows[0];
        chat.IsUnlimited.ShouldBeTrue();
        chat.Limit.ShouldBeNull();
        chat.UsedPercent.ShouldBeNull();
        var premium = snapshot.Windows[1];
        premium.Label.ShouldBe("Premium requests");
        premium.Limit.ShouldBe(20000);
        premium.Used.ShouldBe(10440);
        premium.UsedPercent.ShouldBe(52.2);
        premium.ResetsAt.ShouldBe(reset);
        snapshot.Details["premium_interactions.overageAllowed"].ShouldBe("false");
    }

    [Test]
    public void Copilot_without_entries_is_unsupported()
    {
        CopilotQuotaParser.Parse("copilot", []).Status.ShouldBe(ProviderQuotaStatus.Unsupported);
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
