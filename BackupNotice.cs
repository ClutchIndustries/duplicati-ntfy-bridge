using System.Text.Json;

internal sealed record BackupNotice(string Title, string Message, int Priority, string Tag)
{
    public static BackupNotice? FromReport(JsonElement report, string source)
    {
        var data = Field(report, "Data");
        var extra = Field(report, "Extra");
        var operation = Read(extra, "OperationName") ?? Read(data, "MainOperation");
        if (operation is not null && !operation.Equals("Backup", StringComparison.OrdinalIgnoreCase))
            return null;

        var exception = Field(report, "Exception");
        var fatal = exception.ValueKind == JsonValueKind.Object ||
            exception.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(exception.GetString());
        var result = fatal ? "Fatal" : Read(extra, "ParsedResult") ?? Read(data, "ParsedResult");

        var (status, priority, tag) = result?.Trim().ToUpperInvariant() switch
        {
            "SUCCESS" => ("completed", 3, "white_check_mark"),
            "WARNING" => ("completed with warnings", 4, "warning"),
            "ERROR" or "FATAL" => ("failed", 5, "x"),
            "INTERRUPTED" => ("interrupted", 4, "warning"),
            _ => throw new JsonException("Missing or unsupported backup report status.")
        };

        var backup = Read(extra, "backup-name") ?? "Backup";
        var name = string.Concat(backup.Where(c => !char.IsControl(c)).Take(160)).Trim();
        if (name.Length == 0)
            name = "Backup";

        return new BackupNotice($"Duplicati backup {status}", $"{source} · {name}", priority, tag);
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
