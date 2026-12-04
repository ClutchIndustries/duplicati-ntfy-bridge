using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging.Console;

const string activityLogCategory = "DuplicatiBridge.Activity";
var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.FormatterName = BridgeConsoleFormatter.FormatterName)
    .AddConsoleFormatter<BridgeConsoleFormatter, ConsoleFormatterOptions>();
builder.Logging.AddFilter((category, level) => level >= LogLevel.Warning ||
    category == activityLogCategory && level == LogLevel.Information);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);

var settings = new BridgeSettings();
builder.Services.AddSingleton(services => new ClientConfiguration(builder.Environment.ContentRootPath,
    services.GetRequiredService<ILoggerFactory>().CreateLogger(activityLogCategory)));
builder.Services.AddHostedService(services => services.GetRequiredService<ClientConfiguration>());
builder.Services.AddHttpClient("ntfy", client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

var app = builder.Build();
var activityLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(activityLogCategory);
var clientsConfig = app.Services.GetRequiredService<ClientConfiguration>();
app.Lifetime.ApplicationStarted.Register(() => activityLog.LogInformation("Duplicati ntfy bridge started."));
var clientStatus = new ClientStatusPage();
var console = new ConsoleConnection(settings, clientsConfig, clientStatus, activityLog);
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.MapGet("/app/machines", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var configuration = clientsConfig.Current;
    return configuration.Instances is { } instances
        ? Results.Content(clientStatus.Render(instances.Keys), "text/html; charset=utf-8")
        : Results.Problem("Client configuration is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapPost("/remotecontrol/register/{instance?}", (string? instance, HttpRequest request, IHttpClientFactory clients) =>
{
    var requestId = request.HttpContext.TraceIdentifier;
    activityLog.LogInformation("Registration attempt ({RequestId}).", requestId);
    var configuration = clientsConfig.Current;
    if (configuration.Instances is not { } instances)
        return Results.Problem(detail: configuration.Error, statusCode: StatusCodes.Status503ServiceUnavailable);

    var source = instances.Values.FirstOrDefault(source =>
        (instance is null || source.DisplayName == instance) &&
        source.Matches(request.Query["token"], source.EnrollmentToken));
    if (source is null)
    {
        activityLog.LogWarning("Registration failed ({RequestId}): invalid enrollment credentials.", requestId);
        return Results.Unauthorized();
    }

    var socketUrl = new UriBuilder(new Uri(settings.PublicUrl, "remotecontrol/connect")) { Scheme = "wss" };
    activityLog.LogInformation("Registration succeeded for {Instance} ({RequestId}).", source.DisplayName, requestId);
    request.HttpContext.Response.OnCompleted(() => PublishNoticeAsync(clients,
        "Duplicati instance registered", source.DisplayName, 3, "white_check_mark", CancellationToken.None));
    return Results.Json(new
    {
        jwt = source.SocketToken,
        serverUrl = socketUrl.Uri.AbsoluteUri,
        certificateUrl = new Uri(settings.PublicUrl, "remotecontrol/certificates").AbsoluteUri,
        serverCertificates = new[] { console.GetCertificate() },
        settings = settings.GetClientSettings(source)
    });
});

app.MapGet("/remotecontrol/certificates", () => Results.Json(new[] { console.GetCertificate() }));
app.MapGet("/remotecontrol/connect", console.HandleAsync);

app.MapPost("/reports/{instance?}", (string? instance, HttpRequest request, IHttpClientFactory clients,
    CancellationToken cancellationToken) => HandleReportAsync(instance, request, clients, false, cancellationToken));
app.MapPost("/activity", (HttpRequest request, IHttpClientFactory clients, CancellationToken cancellationToken) =>
    HandleReportAsync(null, request, clients, true, cancellationToken));

app.Run();

async Task<IResult> HandleReportAsync(string? instance, HttpRequest request, IHttpClientFactory clients,
    bool isActivity, CancellationToken cancellationToken)
{
    var configuration = clientsConfig.Current;
    if (configuration.Instances is not { } instances)
        return Results.Problem(detail: configuration.Error, statusCode: StatusCodes.Status503ServiceUnavailable);

    var token = request.Query["token"];
    var source = instances.Values.FirstOrDefault(source =>
        (instance is null || source.DisplayName == instance) &&
        (isActivity ? source.Matches(token, source.ActivityToken) :
            source.MatchesReport(instance, request.Headers.Authorization, token)));
    if (source is null)
    {
        activityLog.LogWarning("Backup report rejected: invalid report credentials.");
        if (!isActivity)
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
        notice = isActivity ? BackupNotice.FromActivityReport(report.RootElement) : BackupNotice.FromReport(report.RootElement);
    }
    catch (JsonException)
    {
        activityLog.LogWarning("Backup report rejected for {Instance}: invalid Duplicati JSON report.", source.DisplayName);
        return Results.BadRequest("Invalid Duplicati JSON report.");
    }

    if (notice is null)
        return Results.NoContent();

    if (!isActivity)
        clientStatus.RecordBackup(source.DisplayName, notice);

    var sizeSummary = notice.Result == "SUCCESS" ? notice.SizeSummary : null;
    activityLog.Log(notice.LogLevel, "Backup {Outcome} for {Instance} / {BackupName} ({Result}).{SizeDetails}",
        notice.Outcome, source.DisplayName, notice.BackupName, notice.Result,
        sizeSummary is null ? "" : $" {sizeSummary}");

    var message = $"{source.DisplayName} · {notice.BackupName}";
    if (sizeSummary is not null)
        message += $"\n{sizeSummary}";

    var published = await PublishNoticeAsync(clients, notice.Title, message, notice.Priority, notice.Tag, cancellationToken);
    return published ? Results.NoContent() : Results.StatusCode(StatusCodes.Status502BadGateway);
}

async Task<bool> PublishNoticeAsync(IHttpClientFactory clients, string title, string message, int priority, string tag,
    CancellationToken cancellationToken)
{
    using var outbound = new HttpRequestMessage(HttpMethod.Post, settings.NtfyUrl)
    {
        Content = JsonContent.Create(new
        {
            topic = settings.NtfyTopic,
            title,
            message,
            priority,
            tags = new[] { tag }
        })
    };
    outbound.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.NtfyToken);

    using var client = clients.CreateClient("ntfy");
    try
    {
        using var response = await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.IsSuccessStatusCode)
            return true;

        activityLog.LogWarning("ntfy returned HTTP {StatusCode} for {Title} ({Message}).",
            (int)response.StatusCode, title, message);
    }
    catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
    {
        activityLog.LogWarning("Publishing to ntfy failed for {Title} ({Message}).", title, message);
    }

    return false;
}
