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
    public string? NtfyToken { get; }
    public string ConsoleKeyPem { get; }
    public IReadOnlyDictionary<string, InstanceSettings> Instances { get; }

    public BridgeSettings(IConfiguration configuration)
    {
        PublicUrl = ReadOrigin(configuration, "Bridge:PublicUrl", requireHttps: true);
        NtfyUrl = ReadOrigin(configuration, "Ntfy:Url", requireHttps: false);
        NtfyTopic = Require(configuration, "Ntfy:Topic");
        if (!Regex.IsMatch(NtfyTopic, @"\A[A-Za-z0-9_-]{1,64}\z"))
            throw new InvalidOperationException("Configure a valid ntfy topic.");

        NtfyToken = configuration["Ntfy:Token"];
        ConsoleKeyPem = File.ReadAllText(Require(configuration, "Bridge:ConsoleKeyFile"));

        var instances = new Dictionary<string, InstanceSettings>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in configuration.GetSection("Bridge:Instances").GetChildren())
        {
            if (!Regex.IsMatch(section.Key, @"\A[a-z0-9][a-z0-9-]{0,62}\z"))
                throw new InvalidOperationException("Instance IDs must use lowercase letters, digits and hyphens.");

            var token = Require(section, "Token");
            if (!Regex.IsMatch(token, @"\A[0-9a-f]{64}\z") || !tokens.Add(token))
                throw new InvalidOperationException($"Give {section.Key} a unique 32-byte lowercase hex token.");

            var displayName = section["DisplayName"] ?? section.Key;
            if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 80 || displayName.Any(char.IsControl))
                throw new InvalidOperationException($"Give {section.Key} a display name between 1 and 80 characters.");

            instances.Add(section.Key, new InstanceSettings(displayName, token));
        }

        if (instances.Count == 0)
            throw new InvalidOperationException("Configure at least one instance in Bridge:Instances.");
        Instances = instances;
    }

    private static string Require(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Configure {key}.");

    private static Uri ReadOrigin(IConfiguration configuration, string key, bool requireHttps)
    {
        if (!Uri.TryCreate(Require(configuration, key), UriKind.Absolute, out var uri) ||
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
    public string SocketToken { get; } = Derive(token, "duplicati/socket");

    public static bool Matches(string? supplied, string expected) =>
        supplied?.Length == expected.Length && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));

    public bool Matches(StringValues supplied, string expected) =>
        supplied.Count == 1 && Matches(supplied[0], expected);

    private static string Derive(string token, string purpose) =>
        WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Convert.FromHexString(token), Encoding.ASCII.GetBytes(purpose)));
}
