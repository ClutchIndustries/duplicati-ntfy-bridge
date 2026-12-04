using System.Net.Http.Headers;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);

var settings = new BridgeSettings();
builder.Services.AddHttpClient("ntfy", client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

var app = builder.Build();
var console = new ConsoleConnection(settings, app.Services.GetRequiredService<ILogger<ConsoleConnection>>());
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.MapPost("/remotecontrol/register/{instance}", (string instance, HttpRequest request) =>
{
    if (!settings.Instances.TryGetValue(instance, out var source) ||
        !source.Matches(request.Query["token"], source.EnrollmentToken))
        return Results.Unauthorized();

    var reportUrl = new UriBuilder(new Uri(settings.PublicUrl, $"reports/{instance}"))
    {
        UserName = instance,
        Password = source.ReportToken
    };
    var socketUrl = new UriBuilder(new Uri(settings.PublicUrl, "remotecontrol/connect")) { Scheme = "wss" };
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

app.MapPost("/reports/{instance}", async (string instance, HttpRequest request, IHttpClientFactory clients,
    CancellationToken cancellationToken) =>
{
    if (!settings.Instances.TryGetValue(instance, out var source) ||
        !source.MatchesReport(instance, request.Headers.Authorization, request.Query["token"]))
    {
        request.HttpContext.Response.Headers.WWWAuthenticate = "Basic realm=\"Duplicati reports\"";
        return Results.Unauthorized();
    }

    if (!request.HasJsonContentType())
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

    BackupNotice? notice;
    try
    {
        using var report = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
        notice = BackupNotice.FromReport(report.RootElement, source.DisplayName);
    }
    catch (JsonException)
    {
        return Results.BadRequest("Invalid Duplicati JSON report.");
    }

    if (notice is null)
        return Results.NoContent();

    using var outbound = new HttpRequestMessage(HttpMethod.Post, settings.NtfyUrl)
    {
        Content = JsonContent.Create(new
        {
            topic = settings.NtfyTopic,
            title = notice.Title,
            message = notice.Message,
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

        app.Logger.LogWarning("ntfy returned HTTP {StatusCode} for {Instance}.", (int)response.StatusCode, instance);
    }
    catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
    {
        app.Logger.LogWarning("Publishing to ntfy failed for {Instance}.", instance);
    }

    return Results.StatusCode(StatusCodes.Status502BadGateway);
});

app.Run();
