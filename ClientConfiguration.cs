using System.Text.Json;
using System.Text.RegularExpressions;

internal sealed class ClientConfiguration(string contentRootPath, ILogger logger) : BackgroundService
{
    private static readonly Regex ClientSection = new(@"\Aclients:(?:[ \t]+#.*)?\z");
    private static readonly Regex ClientEntry = new(@"\A {2}(?<name>[a-z0-9][a-z0-9-]{0,62}):(?:[ \t]+#.*)?\z");
    private static readonly Regex ClientProperty = new(
        """\A {4}(?<name>key|local-password):(?:[ \t]+(?<value>"(?:[^"\\]|\\.)*"|'(?:[^']|'')*'|[^'"#\s].*?))?(?:[ \t]+#.*)?\z""");

    private readonly string path = Path.Combine(contentRootPath, "config", "clients.yml");
    private volatile Snapshot current = new(null, "Client configuration is loading.");
    private string? lastContent;

    public Snapshot Current => current;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            await ReloadAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ReloadAsync(CancellationToken cancellationToken)
    {
        string content;
        try
        {
            content = await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lastContent = null;
            SetError(ex is FileNotFoundException or DirectoryNotFoundException
                ? "Client configuration file config/clients.yml was not found."
                : "Client configuration file config/clients.yml could not be read.");
            return;
        }

        if (content == lastContent)
            return;

        logger.LogInformation("Detected a change to config/clients.yml.");
        lastContent = content;
        try
        {
            var instances = ReadInstances(content);
            SetCurrent(new(instances, null));
            logger.LogInformation("Loaded {Count} clients from config/clients.yml.", instances.Count);
        }
        catch (FormatException ex)
        {
            SetError(ex.Message);
        }
    }

    private void SetError(string error)
    {
        if (current.Error == error)
            return;

        SetCurrent(new(null, error));
        logger.LogWarning("{ClientConfigurationError}", error);
    }

    private void SetCurrent(Snapshot replacement)
    {
        var previous = current;
        current = replacement;
        previous.SignalChange();
    }

    private static Dictionary<string, InstanceSettings> ReadInstances(string content)
    {
        var instances = new Dictionary<string, InstanceSettings>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        using var reader = new StringReader(content);
        var foundSection = false;
        string? client = null;
        string? key = null;
        string? password = null;
        var hasPassword = false;
        var clientLine = 0;
        var lineNumber = 0;
        while (reader.ReadLine() is { } rawLine)
        {
            lineNumber++;
            var line = rawLine.TrimEnd();
            if (line.Length == 0 || line.TrimStart().StartsWith('#'))
                continue;

            if (!foundSection)
            {
                if (!ClientSection.IsMatch(line))
                    throw new FormatException($"Expected a top-level clients mapping in clients.yml at line {lineNumber}.");

                foundSection = true;
                continue;
            }

            var entry = ClientEntry.Match(line);
            if (entry.Success)
            {
                AddClient();
                client = entry.Groups["name"].Value;
                clientLine = lineNumber;
                key = password = null;
                hasPassword = false;
                continue;
            }

            var property = ClientProperty.Match(line);
            if (client is null || !property.Success)
                throw new FormatException($"Invalid client entry in clients.yml at line {lineNumber}. Indent client names two spaces and their fields four spaces.");

            var value = ReadScalar(property.Groups["value"].Value, lineNumber);
            if (property.Groups["name"].Value == "key")
            {
                if (key is not null)
                    throw new FormatException($"Duplicate key field in clients.yml at line {lineNumber}.");

                if (value is null || !Regex.IsMatch(value, @"\A[0-9a-f]{64}\z") || !tokens.Add(value))
                    throw new FormatException($"Use a unique 32-byte lowercase hex key in clients.yml at line {lineNumber}.");

                key = value;
            }
            else
            {
                if (hasPassword)
                    throw new FormatException($"Duplicate local-password field in clients.yml at line {lineNumber}.");

                if (value is not null && string.IsNullOrWhiteSpace(value))
                    throw new FormatException($"Use a nonblank local-password in clients.yml at line {lineNumber}, or omit it.");

                password = value;
                hasPassword = true;
            }
        }

        AddClient();
        if (instances.Count == 0)
            throw new FormatException("Configure at least one client under clients in clients.yml.");

        return instances;

        void AddClient()
        {
            if (client is null)
                return;

            if (key is null)
                throw new FormatException($"Missing client key in clients.yml at line {clientLine}.");

            if (!instances.TryAdd(client, new InstanceSettings(client, key, password)))
                throw new FormatException($"Duplicate client name in clients.yml at line {clientLine}.");
        }
    }

    private static string? ReadScalar(string value, int lineNumber)
    {
        if (value is "" or "~" or "null" or "Null" or "NULL")
            return null;

        if (value.StartsWith('\''))
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);

        if (value.StartsWith('"'))
        {
            try
            {
                return JsonSerializer.Deserialize<string>(value);
            }
            catch (JsonException)
            {
                throw new FormatException($"Invalid double-quoted value in clients.yml at line {lineNumber}.");
            }
        }

        if ("!&*{}[],|>@`%".Contains(value[0]) || value.EndsWith(':') || value.Contains(": ", StringComparison.Ordinal) ||
            value.Contains(":\t", StringComparison.Ordinal))
            throw new FormatException($"Quote the value in clients.yml at line {lineNumber}.");

        return value;
    }

    public sealed record Snapshot(IReadOnlyDictionary<string, InstanceSettings>? Instances, string? Error)
    {
        private readonly TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Changed => changed.Task;

        public void SignalChange() => changed.TrySetResult();
    }
}
