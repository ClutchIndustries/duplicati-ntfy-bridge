using System.Text.RegularExpressions;

internal sealed class ClientConfiguration(string contentRootPath, ILogger logger) : BackgroundService
{
    // Client configuration uses a flat YAML mapping with simple names and scalar values.
    private static readonly Regex ClientEntry = new(
        """\A(?<name>[a-z0-9][a-z0-9-]{0,62}):[ \t]+(?<quote>['"]?)(?<token>[a-z0-9_-]+)\k<quote>(?:[ \t]+#.*)?\z""");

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
            current = new(instances, null);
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

        current = new(null, error);
        logger.LogWarning("{ClientConfigurationError}", error);
    }

    private static Dictionary<string, InstanceSettings> ReadInstances(string content)
    {
        var instances = new Dictionary<string, InstanceSettings>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        using var reader = new StringReader(content);
        var lineNumber = 0;
        while (reader.ReadLine() is { } rawLine)
        {
            lineNumber++;
            var line = rawLine.TrimEnd();
            if (line.Length == 0 || line.TrimStart().StartsWith('#'))
                continue;

            var entry = ClientEntry.Match(line);
            if (!entry.Success)
                throw new FormatException($"Invalid entry in clients.yml at line {lineNumber}. Use an unindented client name followed by its key.");

            var name = entry.Groups["name"].Value;
            var token = entry.Groups["token"].Value;
            if (!Regex.IsMatch(token, @"\A[0-9a-f]{64}\z") || !tokens.Add(token))
                throw new FormatException($"Use a unique 32-byte lowercase hex key in clients.yml at line {lineNumber}.");

            if (!instances.TryAdd(name, new InstanceSettings(name, token)))
                throw new FormatException($"Duplicate client name in clients.yml at line {lineNumber}.");
        }

        if (instances.Count == 0)
            throw new FormatException("Configure at least one client in clients.yml.");

        return instances;
    }

    public sealed record Snapshot(IReadOnlyDictionary<string, InstanceSettings>? Instances, string? Error);
}
