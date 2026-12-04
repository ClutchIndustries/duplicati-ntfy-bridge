using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

internal sealed class BridgeSettings
{
    public Uri PublicUrl { get; }
    public Uri NtfyUrl { get; }
    public string NtfyTopic { get; }
    public string NtfyToken { get; }
    public string ConsoleKeyPath { get; }

    public BridgeSettings()
    {
        PublicUrl = ReadOrigin("BRIDGE_PUBLIC_URL", requireHttps: true);
        NtfyUrl = ReadOrigin("NTFY_URL", requireHttps: false);
        NtfyTopic = Require("NTFY_TOPIC");
        if (!Regex.IsMatch(NtfyTopic, @"\A[A-Za-z0-9_-]{1,64}\z"))
            throw new InvalidOperationException("Configure a valid topic in NTFY_TOPIC.");

        NtfyToken = Require("NTFY_TOKEN");
        if (!Regex.IsMatch(NtfyToken, @"\A[A-Za-z0-9._~+/-]+=*\z"))
            throw new InvalidOperationException("Configure a valid bearer token in NTFY_TOKEN.");

        ConsoleKeyPath = Require("BRIDGE_CONSOLE_KEY_PATH");
    }

    public Dictionary<string, string> GetClientSettings(InstanceSettings source)
    {
        var reportUrl = new UriBuilder(new Uri(PublicUrl, "reports")) { UserName = source.ReportToken };
        var activityUrl = QueryHelpers.AddQueryString(new Uri(PublicUrl, "activity").AbsoluteUri,
            "token", source.ActivityToken);

        return new Dictionary<string, string>
        {
            ["reportingurl"] = reportUrl.Uri.AbsoluteUri,
            ["activityurl"] = activityUrl,
            ["dashboardurl"] = PublicUrl.AbsoluteUri
        };
    }

    private static string Require(string key) =>
        Environment.GetEnvironmentVariable(key) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Configure {key}.");

    private static Uri ReadOrigin(string key, bool requireHttps)
    {
        if (!Uri.TryCreate(Require(key), UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || !requireHttps && uri.Scheme == "http") ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException($"Configure {key} as a server origin with no path, credentials or query.");
        return uri;
    }
}

internal sealed class InstanceSettings(string displayName, string token, string? localPassword)
{
    public string DisplayName { get; } = displayName;
    public string EnrollmentToken { get; } = token;
    public string ReportToken { get; } = Derive(token, "duplicati/report");
    public string ActivityToken { get; } = Derive(token, "duplicati/activity");
    public string SocketToken { get; } = Derive(token, "duplicati/socket");
    public string? LocalPassword { get; } = localPassword;
    public string? LocalPasswordVersion { get; } = localPassword is null ? null : Derive(token, $"duplicati/local-password:{localPassword}");

    public static bool Matches(string? supplied, string expected) =>
        supplied?.Length == expected.Length && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));

    public bool Matches(StringValues supplied, string expected) =>
        supplied.Count == 1 && Matches(supplied[0], expected);

    public bool MatchesReport(string? instance, StringValues authorization, StringValues queryToken)
    {
        if (authorization.Count == 0)
            return Matches(queryToken, ReportToken);

        if (authorization.Count != 1 || !AuthenticationHeaderValue.TryParse(authorization[0], out var header) ||
            !header.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            return false;

        var credentials = instance is null ? $"{ReportToken}:" : $"{instance}:{ReportToken}";
        var expected = Convert.ToBase64String(Encoding.ASCII.GetBytes(credentials));
        return Matches(header.Parameter, expected);
    }

    private static string Derive(string token, string purpose) =>
        WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Convert.FromHexString(token), Encoding.ASCII.GetBytes(purpose)));
}
