using System.Collections;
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
    public IReadOnlyDictionary<string, InstanceSettings> Instances { get; }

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
        Instances = ReadInstances();
    }

    private static Dictionary<string, InstanceSettings> ReadInstances()
    {
        const string prefix = "DUPLICATI_CLIENT_";
        var instances = new Dictionary<string, InstanceSettings>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            if (variable.Key is not string name || !name.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var suffix = name[prefix.Length..];
            if (!Regex.IsMatch(suffix, @"\A[A-Z0-9][A-Z0-9_]{0,62}\z"))
                throw new InvalidOperationException("Use 1–63 uppercase letters, digits or underscores after DUPLICATI_CLIENT_, starting with a letter or digit.");

            if (variable.Value is not string token || !Regex.IsMatch(token, @"\A[0-9a-f]{64}\z") || !tokens.Add(token))
                throw new InvalidOperationException($"Give {name} a unique 32-byte lowercase hex key.");

            var id = suffix.ToLowerInvariant().Replace('_', '-');
            instances.Add(id, new InstanceSettings(id, token));
        }

        if (instances.Count == 0)
            throw new InvalidOperationException("Configure at least one DUPLICATI_CLIENT_<NAME> environment variable.");

        return instances;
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

internal sealed class InstanceSettings(string displayName, string token)
{
    public string DisplayName { get; } = displayName;
    public string EnrollmentToken { get; } = token;
    public string ReportToken { get; } = Derive(token, "duplicati/report");
    public string ActivityToken { get; } = Derive(token, "duplicati/activity");
    public string SocketToken { get; } = Derive(token, "duplicati/socket");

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
