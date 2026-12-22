using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// The answer of one read of Claude's OAuth usage endpoint.
/// </summary>
/// <param name="Body">The response body, or <see langword="null" /> when the endpoint was not asked or did not answer.</param>
/// <param name="SkipReason">Why there is no body, such as an expired sign-in.</param>
internal sealed record ClaudeCodeUsageRead(string? Body, string? SkipReason)
{
    public static ClaudeCodeUsageRead Skipped(string reason) => new(null, reason);
}

/// <summary>
/// Reads the usage endpoint that Claude Code itself reads for <c>/limit-reset</c>. <c>claude -p /usage</c> does not print the
/// limit resets, so the Claude probe asks for them here.
/// </summary>
internal interface IClaudeCodeUsageReader
{
    Task<ClaudeCodeUsageRead> ReadAsync(
        IReadOnlyDictionary<string, string?> environment,
        string? cliVersion,
        CancellationToken cancellationToken);
}

/// <summary>
/// Sends <c>GET https://api.anthropic.com/api/oauth/usage?cedar_ember=1&amp;skip_spend=1</c> with the access token Claude Code
/// keeps for its sign-in. The request only reads: using a reset is a separate call that this reader never makes. The token is
/// never refreshed, because a refresh rotates the refresh token and would sign Claude Code out; an expired token skips the
/// read until Claude Code refreshes it on its next run.
/// </summary>
internal sealed class ClaudeOAuthUsageReader : IClaudeCodeUsageReader
{
    /// <summary>The request the reader sends, for snapshot details.</summary>
    public const string Source = "GET /api/oauth/usage?cedar_ember=1";

    private const string DefaultBaseUrl = "https://api.anthropic.com";
    private const string RequestPath = "/api/oauth/usage?cedar_ember=1&skip_spend=1";
    private const string FallbackCliVersion = "2.1.354";

    private static readonly TimeSpan ExpirySkew = TimeSpan.FromMinutes(1);
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly string _baseUrl;
    private readonly IClaudeKeychainReader _keychainReader;
    private readonly Func<bool> _isMacOS;

    public ClaudeOAuthUsageReader(
        HttpClient? httpClient = null,
        TimeProvider? timeProvider = null,
        string? baseUrl = null,
        IClaudeKeychainReader? keychainReader = null,
        Func<bool>? isMacOS = null)
    {
        _httpClient = httpClient ?? SharedClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _baseUrl = (baseUrl ?? DefaultBaseUrl).TrimEnd('/');
        _keychainReader = keychainReader ?? new MacSecurityKeychainReader();
        _isMacOS = isMacOS ?? OperatingSystem.IsMacOS;
    }

    public async Task<ClaudeCodeUsageRead> ReadAsync(
        IReadOnlyDictionary<string, string?> environment,
        string? cliVersion,
        CancellationToken cancellationToken)
    {
        var token = await ReadAccessTokenAsync(environment, cancellationToken).ConfigureAwait(false);
        if (token.Value is null)
        {
            return ClaudeCodeUsageRead.Skipped(token.SkipReason!);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + RequestPath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
        request.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            $"claude-cli/{(string.IsNullOrWhiteSpace(cliVersion) ? FallbackCliVersion : cliVersion)} (external, cli)");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return ClaudeCodeUsageRead.Skipped($"The usage endpoint answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        return new ClaudeCodeUsageRead(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), null);
    }

    private async Task<(string? Value, string? SkipReason)> ReadAccessTokenAsync(
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken)
    {
        if (Lookup(environment, "CLAUDE_CODE_OAUTH_TOKEN") is { } environmentToken)
        {
            return (environmentToken, null);
        }

        // On macOS Claude Code keeps its sign-in in the login Keychain and only falls back to the file.
        string? keychainService = null;
        if (_isMacOS())
        {
            keychainService = KeychainServiceName(environment);
            if (await _keychainReader.ReadPasswordAsync(keychainService, cancellationToken).ConfigureAwait(false) is { Length: > 0 } stored)
            {
                return FromCredentials(stored, $"The Keychain item {keychainService}");
            }
        }

        var path = CredentialsPath(environment);
        if (path is null || !File.Exists(path))
        {
            return (null, keychainService is null
                ? "Claude Code keeps no credentials file here."
                : $"Claude Code keeps no sign-in in the Keychain item {keychainService} or in a credentials file.");
        }

        return FromCredentials(
            await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false),
            "The Claude Code credentials file");
    }

    /// <summary>
    /// Gets the Keychain service Claude Code stores its OAuth sign-in under: <c>Claude Code-credentials</c>, with the first eight
    /// hex digits of the SHA-256 of <c>CLAUDE_CONFIG_DIR</c> appended when that variable is set.
    /// </summary>
    internal static string KeychainServiceName(IReadOnlyDictionary<string, string?> environment)
    {
        const string service = "Claude Code-credentials";
        if (Lookup(environment, "CLAUDE_CONFIG_DIR") is not { } configDirectory)
        {
            return service;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(configDirectory)));
        return $"{service}-{hash[..8]}";
    }

    private (string? Value, string? SkipReason) FromCredentials(string json, string origin)
    {
        if (!QuotaJson.TryParseObject(json, out var root)
            || QuotaJson.Get(root, "claudeAiOauth") is not { ValueKind: JsonValueKind.Object } oauth
            || QuotaJson.GetString(oauth, "accessToken") is not { Length: > 0 } accessToken)
        {
            return (null, $"{origin} holds no OAuth sign-in.");
        }

        if (QuotaJson.GetTime(oauth, "expiresAt") is { } expiresAt && expiresAt - ExpirySkew <= _timeProvider.GetUtcNow())
        {
            return (null, "The Claude Code access token has expired; it is refreshed on Claude Code's next run.");
        }

        return (accessToken, null);
    }

    private static string? CredentialsPath(IReadOnlyDictionary<string, string?> environment)
    {
        if (Lookup(environment, "CLAUDE_CONFIG_DIR") is { } configDirectory)
        {
            return Path.Combine(configDirectory, ".credentials.json");
        }

        var home = Lookup(environment, "HOME")
                   ?? Lookup(environment, "USERPROFILE")
                   ?? (environment.Count > 0 ? null : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".claude", ".credentials.json");
    }

    // The resolved environment is the whole environment the CLI runs with; the process environment is only read when the probe
    // has no resolver and passes an empty one.
    private static string? Lookup(IReadOnlyDictionary<string, string?> environment, string name)
    {
        var value = environment.Count > 0
            ? environment.GetValueOrDefault(name)
            : Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

/// <summary>
/// Reads one generic password from the macOS login Keychain.
/// </summary>
internal interface IClaudeKeychainReader
{
    /// <returns>The password, or <see langword="null" /> when there is no such item or it cannot be read.</returns>
    Task<string?> ReadPasswordAsync(string service, CancellationToken cancellationToken);
}

/// <summary>
/// Runs <c>/usr/bin/security find-generic-password -s &lt;service&gt; -w</c>, as Claude Code does. The password is read from
/// standard output and never logged. A locked Keychain or an access prompt that nobody answers ends after five seconds.
/// </summary>
internal sealed class MacSecurityKeychainReader : IClaudeKeychainReader
{
    private const string SecurityPath = "/usr/bin/security";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    public async Task<string?> ReadPasswordAsync(string service, CancellationToken cancellationToken)
    {
        if (!File.Exists(SecurityPath))
        {
            return null;
        }

        var startInfo = new ProcessStartInfo(SecurityPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in (string[])["find-generic-password", "-s", service, "-w"])
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return null;
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(ReadTimeout);
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeoutSource.Token);
            var error = process.StandardError.ReadToEndAsync(timeoutSource.Token);
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
            var password = (await output.ConfigureAwait(false)).Trim();
            await error.ConfigureAwait(false);
            return process.ExitCode == 0 && password.Length > 0 ? password : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }
}
