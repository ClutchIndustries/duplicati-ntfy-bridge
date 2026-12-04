using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Console;

const string activityLogCategory = "DuplicatiBridge.Activity";
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.ColorBehavior = LoggerColorBehavior.Disabled;
});
builder.Logging.AddFilter((category, level) => level >= LogLevel.Warning ||
    category == activityLogCategory && level == LogLevel.Information);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);

var settings = new BridgeSettings();
builder.Services.AddHttpClient("ntfy", client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

var app = builder.Build();
var activityLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(activityLogCategory);
var console = new ConsoleConnection(settings, app.Services.GetRequiredService<ILogger<ConsoleConnection>>());
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.MapPost("/remotecontrol/register/{instance?}", (string? instance, HttpRequest request) =>
{
    var requestId = request.HttpContext.TraceIdentifier;
    activityLog.LogInformation("Registration attempt ({RequestId}).", requestId);
    var source = settings.Instances.Values.FirstOrDefault(source =>
        (instance is null || source.DisplayName == instance) &&
        source.Matches(request.Query["token"], source.EnrollmentToken));
    if (source is null)
    {
        activityLog.LogWarning("Registration failed ({RequestId}): invalid enrollment credentials.", requestId);
        return Results.Unauthorized();
    }

    var reportUrl = new UriBuilder(new Uri(settings.PublicUrl, "reports"))
    {
        UserName = source.ReportToken
    };
    var socketUrl = new UriBuilder(new Uri(settings.PublicUrl, "remotecontrol/connect")) { Scheme = "wss" };
    activityLog.LogInformation("Registration succeeded for {Instance} ({RequestId}).", source.DisplayName, requestId);
    return Results.Json(new
    {
        jwt = source.SocketToken,
        serverUrl = socketUrl.Uri.AbsoluteUri,
        certificateUrl = new Uri(settings.PublicUrl, "remotecontrol/certificates").AbsoluteUri,
        serverCertificates = new[] { console.GetCertificate() },
        settings = new Dictionary<string, string> { ["reportingurl"] = reportUrl.Uri.AbsoluteUri }
    });
});

app.MapGet("/remotecontrol/certificates", () => Results.Json(new[] { console.GetCertificate() }));
app.MapGet("/remotecontrol/connect", console.HandleAsync);

app.MapPost("/reports/{instance?}", async (string? instance, HttpRequest request, IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    var source = settings.Instances.Values.FirstOrDefault(source =>
        (instance is null || source.DisplayName == instance) &&
        source.MatchesReport(instance, request.Headers.Authorization, request.Query["token"]));
    if (source is null)
    {
        activityLog.LogWarning("Backup report rejected: invalid report credentials.");
        request.HttpContext.Response.Headers.WWWAuthenticate = "Basic realm=\"Duplicati reports\"";
        return Results.Unauthorized();
    }

    if (!request.HasJsonContentType())
    {
        activityLog.LogWarning("Backup report rejected for {Instance}: expected JSON.", source.DisplayName);
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    }

    BackupNotice? notice;
    try
    {
        using var report = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
        notice = BackupNotice.FromReport(report.RootElement);
    }
    catch (JsonException)
    {
        activityLog.LogWarning("Backup report rejected for {Instance}: invalid Duplicati JSON report.", source.DisplayName);
        return Results.BadRequest("Invalid Duplicati JSON report.");
    }

    if (notice is null)
        return Results.NoContent();

    activityLog.Log(notice.LogLevel, "Backup {Outcome} for {Instance} / {BackupName} ({Result}).",
        notice.Succeeded ? "succeeded" : "failed", source.DisplayName, notice.BackupName, notice.Result);

    using var outbound = new HttpRequestMessage(HttpMethod.Post, settings.NtfyUrl)
    {
        Content = JsonContent.Create(new
        {
            topic = settings.NtfyTopic,
            title = notice.Title,
            message = $"{source.DisplayName} · {notice.BackupName}",
            priority = notice.Priority,
            tags = new[] { notice.Tag }
        })
    };
    outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.NtfyToken);

    using var client = clients.CreateClient("ntfy");
    try
    {
        using var response = await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.IsSuccessStatusCode)
            return Results.NoContent();

        activityLog.LogWarning("ntfy returned HTTP {StatusCode} for {Instance} / {BackupName}.",
            (int)response.StatusCode, source.DisplayName, notice.BackupName);
    }
    catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
    {
        activityLog.LogWarning("Publishing to ntfy failed for {Instance} / {BackupName}.",
            source.DisplayName, notice.BackupName);
    }

    return Results.StatusCode(StatusCodes.Status502BadGateway);
});

app.Run();
