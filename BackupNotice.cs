using System.Globalization;
using System.Text.Json;

internal sealed record BackupNotice(string Title, string BackupName, string Result, int Priority, string Tag,
    string? SizeSummary = null, DateTimeOffset? CompletedAt = null)
{
    private static readonly string[] SizeUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    public string Outcome => Result switch
    {
        "STARTED" => "started",
        "SUCCESS" or "WARNING" => "succeeded",
        _ => "failed"
    };

    public LogLevel LogLevel => Result switch
    {
        "STARTED" or "SUCCESS" => LogLevel.Information,
        "ERROR" or "FATAL" => LogLevel.Error,
        _ => LogLevel.Warning
    };

    public static BackupNotice? FromReport(JsonElement report)
    {
        var data = Field(report, "Data");
        var extra = Field(report, "Extra");
        var operation = Read(extra, "OperationName") ?? Read(data, "MainOperation");
        if (operation is not null && !operation.Equals("Backup", StringComparison.OrdinalIgnoreCase))
            return null;

        var exception = Field(report, "Exception");
        var fatal = exception.ValueKind == JsonValueKind.Object ||
            exception.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(exception.GetString());
        var result = fatal ? "FATAL" : (Read(extra, "ParsedResult") ?? Read(data, "ParsedResult"))?.Trim().ToUpperInvariant();

        var (status, priority, tag) = result switch
        {
            "SUCCESS" => ("completed", 2, "white_check_mark"),
            "WARNING" => ("completed with warnings", 3, "warning"),
            "ERROR" or "FATAL" => ("failed", 5, "x"),
            "INTERRUPTED" => ("interrupted", 3, "warning"),
            _ => throw new JsonException("Missing or unsupported backup report status.")
        };

        var name = NormalizeBackupName(Read(extra, "backup-name"));
        var localSize = FormatSize(Field(data, "SizeOfExaminedFiles"));
        var remoteSize = FormatSize(Field(Field(data, "BackendStatistics"), "KnownFileSize"));
        var sizeSummary = result == "SUCCESS" || localSize is not null || remoteSize is not null
            ? $"Local source: {localSize ?? "unavailable"} · Remote stored: {remoteSize ?? "unavailable"}"
            : null;
        DateTimeOffset? completedAt = DateTimeOffset.TryParse(Read(data, "EndTime"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var endTime) && endTime != DateTimeOffset.MinValue ? endTime : null;

        return new BackupNotice($"Duplicati backup {status}", name, result, priority, tag, sizeSummary, completedAt);
    }

    public static BackupNotice? FromActivityReport(JsonElement report)
    {
        if (!string.Equals(Read(report, "Operation"), "Backup", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Read(report, "Status"), "Started", StringComparison.OrdinalIgnoreCase))
            return null;

        var name = NormalizeBackupName(Read(Field(report, "Metadata"), "BackupName"));
        return new BackupNotice("Duplicati backup started", name, "STARTED", 2, "arrow_forward");
    }

    private static string? FormatSize(JsonElement field)
    {
        if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var bytes) || bytes < 0)
            return null;

        decimal size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < SizeUnits.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return FormattableString.Invariant($"{size:0.##} {SizeUnits[unit]}");
    }

    private static string NormalizeBackupName(string? backup)
    {
        if (backup is null)
            return "Backup";

        var name = string.Concat(backup.Where(c => !char.IsControl(c)).Take(160)).Trim();
        return name.Length == 0 ? "Backup" : name;
    }

    private static string? Read(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static JsonElement Field(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return property.Value;

        return default;
    }
}
