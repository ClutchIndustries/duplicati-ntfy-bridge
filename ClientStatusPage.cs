using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;

internal sealed class ClientStatusPage
{
    private readonly ConcurrentDictionary<string, ClientStatus> statuses = new(StringComparer.Ordinal);

    public void RecordHeartbeat(string client)
    {
        var receivedAt = DateTimeOffset.UtcNow;
        statuses.AddOrUpdate(client, new ClientStatus(LastHeartbeat: receivedAt), (_, status) =>
            status.LastHeartbeat >= receivedAt ? status : status with { LastHeartbeat = receivedAt });
    }

    public void RecordBackup(string client, BackupNotice notice)
    {
        var completedAt = notice.CompletedAt ?? DateTimeOffset.UtcNow;
        statuses.AddOrUpdate(client, new ClientStatus(LastBackup: completedAt, LastBackupSize: notice.SizeSummary),
            (_, status) => status.LastBackup > completedAt ? status :
                status with { LastBackup = completedAt, LastBackupSize = notice.SizeSummary });
    }

    public string Render(IEnumerable<string> clients)
    {
        var html = new StringBuilder("""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Duplicati clients</title>
              <style>
                :root { color-scheme: light dark; }
                body { font: 1rem system-ui, sans-serif; max-width: 64rem; margin: 2rem auto; padding: 0 1rem; }
                .table-container { overflow-x: auto; }
                table { border-collapse: collapse; width: 100%; }
                th, td { padding: .75rem; text-align: left; border-bottom: 1px solid GrayText; }
                time { white-space: nowrap; }
              </style>
            </head>
            <body>
              <main>
                <h1>Duplicati clients</h1>
                <div class="table-container">
                  <table>
                    <thead><tr><th scope="col">Client</th><th scope="col">Last heartbeat</th><th scope="col">Last backup</th><th scope="col">Last backup size</th></tr></thead>
                    <tbody>

            """);

        foreach (var client in clients.Order(StringComparer.Ordinal))
        {
            var status = statuses.GetValueOrDefault(client);
            html.Append("<tr><th scope=\"row\">").Append(HtmlEncoder.Default.Encode(client)).Append("</th><td>")
                .Append(FormatTime(status?.LastHeartbeat)).Append("</td><td>")
                .Append(FormatTime(status?.LastBackup)).Append("</td><td>")
                .Append(HtmlEncoder.Default.Encode(status?.LastBackupSize ?? "—")).AppendLine("</td></tr>");
        }

        return html.Append("</tbody></table></div></main></body></html>").ToString();
    }

    private static string FormatTime(DateTimeOffset? value)
    {
        if (value is null)
            return "—";

        var utc = value.Value.UtcDateTime;
        return string.Create(CultureInfo.InvariantCulture,
            $"<time datetime=\"{utc:O}\">{utc:yyyy-MM-dd HH:mm:ss} UTC</time>");
    }

    private sealed record ClientStatus(DateTimeOffset? LastHeartbeat = null, DateTimeOffset? LastBackup = null,
        string? LastBackupSize = null);
}
