using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

internal sealed class ConsoleConnection
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly BridgeSettings settings;
    private readonly ClientConfiguration clientsConfig;
    private readonly ClientStatusPage clientStatus;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, string> settingsAcknowledged = new(StringComparer.Ordinal);
    private readonly string privateKeyPem;
    private readonly string publicKey;
    private readonly string publicKeyHash;

    public ConsoleConnection(BridgeSettings settings, ClientConfiguration clientsConfig, ClientStatusPage clientStatus,
        ILogger logger)
    {
        this.settings = settings;
        this.clientsConfig = clientsConfig;
        this.clientStatus = clientStatus;
        this.logger = logger;
        privateKeyPem = LoadOrCreatePrivateKey(settings.ConsoleKeyPath);
        using var rsa = OpenPrivateKey();
        // Exporting the private key verifies that the configured PEM contains it.
        var privateKey = rsa.ExportPkcs8PrivateKey();
        CryptographicOperations.ZeroMemory(privateKey);
        if (rsa.KeySize < 2048)
            throw new InvalidOperationException("The console key must be at least 2048 bits.");

        publicKey = rsa.ExportRSAPublicKeyPem();
        publicKeyHash = WebEncoders.Base64UrlEncode(SHA256.HashData(rsa.ExportRSAPublicKey()));
    }

    public object GetCertificate() => new
    {
        publicKeyHash,
        publicKey,
        obtained = DateTimeOffset.UtcNow,
        expiry = DateTimeOffset.UtcNow.AddYears(1)
    };

    public async Task HandleAsync(HttpContext context)
    {
        var configuration = clientsConfig.Current;
        if (configuration.Instances is null)
        {
            await Results.Problem(detail: configuration.Error, statusCode: StatusCodes.Status503ServiceUnavailable)
                .ExecuteAsync(context);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var serverKey = OpenPrivateKey();
        var cancellationToken = context.RequestAborted;
        try
        {
            var welcome = new Envelope("server", "client", "welcome", Guid.NewGuid().ToString(),
                JsonSerializer.Serialize(new
                {
                    publicKeyHash,
                    machineName = "Duplicati ntfy bridge",
                    serverVersion = "1.0.0",
                    supportedProtocolVersions = new[] { 2 }
                }, Json), null);

            var buffer = new byte[32 * 1024];
            Envelope? auth;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await SendAsync(socket, JsonSerializer.Serialize(welcome, Json), timeout.Token);
                auth = await ReceiveAsync(socket, serverKey, buffer, timeout.Token);
            }

            if (auth is not { Type: "auth", To: "server", Payload: { } payload } ||
                auth.MessageId != welcome.MessageId || !Guid.TryParse(auth.From, out _))
                return;

            var credentials = JsonSerializer.Deserialize<AuthPayload>(payload, Json);
            if (credentials is null || credentials.ProtocolVersion != 2 || string.IsNullOrWhiteSpace(credentials.PublicKey))
                return;

            var source = clientsConfig.Current.Instances?.Values.FirstOrDefault(source =>
                InstanceSettings.Matches(credentials.Token, source.SocketToken));
            if (source is null)
                return;

            using var clientKey = RSA.Create();
            clientKey.ImportFromPem(credentials.PublicKey);
            if (clientKey.KeySize is < 2048 or > 4096 || credentials.PublicKey.Contains("PRIVATE KEY", StringComparison.Ordinal))
                return;

            var accepted = JsonSerializer.Serialize(new { accepted = true, willReplaceToken = false }, Json);
            await SendEncryptedAsync(socket, new Envelope("server", auth.From, "auth", auth.MessageId, accepted, null),
                clientKey, cancellationToken);

            if (settingsAcknowledged.TryAdd(source.DisplayName, ""))
                logger.LogInformation("First Console connection since bridge startup for {Instance}.", source.DisplayName);

            string? settingsMessageId = null;
            if (settingsAcknowledged[source.DisplayName] != source.SocketToken)
            {
                settingsMessageId = Guid.NewGuid().ToString();
                var update = JsonSerializer.Serialize(new
                {
                    command = "updatesettings",
                    parameters = settings.GetClientSettings(source)
                }, Json);
                logger.LogInformation("Sending Console reporting settings to {Instance}.", source.DisplayName);
                await SendEncryptedAsync(socket, new Envelope("server", auth.From, "control", settingsMessageId, update, null),
                    clientKey, cancellationToken);
            }

            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                var message = await ReceiveAsync(socket, serverKey, buffer, timeout.Token);
                if (message is null)
                    return;

                var configuredSource = clientsConfig.Current.Instances?.GetValueOrDefault(source.DisplayName);
                if (configuredSource?.SocketToken != source.SocketToken)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Client configuration changed.", timeout.Token);
                    return;
                }

                if (message.From != auth.From || message.To != "server")
                    continue;

                if (message.Type == "ping")
                {
                    clientStatus.RecordHeartbeat(source.DisplayName);
                    await SendEncryptedAsync(socket, new Envelope("server", auth.From, "pong", message.MessageId, null, null),
                        clientKey, timeout.Token);
                }
                else if (message.Type == "control" && settingsMessageId is not null && message.MessageId == settingsMessageId)
                {
                    settingsMessageId = null;
                    var response = message.Payload is null ? null : JsonSerializer.Deserialize<ControlResponse>(message.Payload, Json);
                    if (response?.Success == true)
                    {
                        settingsAcknowledged[source.DisplayName] = source.SocketToken;
                        logger.LogInformation("Console reporting settings updated for {Instance}.", source.DisplayName);
                    }
                    else
                        logger.LogWarning("Console reporting settings update failed for {Instance}.", source.DisplayName);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or CryptographicException
            or JsonException or ArgumentException or FormatException)
        {
            logger.LogDebug("Duplicati console connection ended ({ExceptionType}).", ex.GetType().Name);
        }
    }

    private static string LoadOrCreatePrivateKey(string path)
    {
        if (File.Exists(path))
            return File.ReadAllText(path);

        using var key = RSA.Create(2048);
        var pem = key.ExportPkcs8PrivateKeyPem();
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Options = FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        try
        {
            // Write the complete PEM before publishing it so a restart cannot read a partial key.
            using (var writer = new StreamWriter(new FileStream(temporaryPath, options)))
                writer.Write(pem);

            File.Move(temporaryPath, path, overwrite: false);
            return pem;
        }
        catch (IOException) when (File.Exists(path))
        {
            return File.ReadAllText(path);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private RSA OpenPrivateKey()
    {
        var key = RSA.Create();
        try
        {
            key.ImportFromPem(privateKeyPem);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static async Task<Envelope?> ReceiveAsync(WebSocket socket, RSA serverKey, byte[] buffer, CancellationToken token)
    {
        var count = 0;
        while (count < buffer.Length)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(count), token);
            if (frame.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token);
                return null;
            }

            if (frame.MessageType != WebSocketMessageType.Text)
                return null;

            count += frame.Count;
            if (frame.EndOfMessage)
                return JsonSerializer.Deserialize<Envelope>(ConsoleEncryption.Decrypt(buffer.AsSpan(0, count), serverKey), Json);
        }

        return null;
    }

    private static ValueTask SendAsync(WebSocket socket, string text, CancellationToken token) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, token);

    private static ValueTask SendEncryptedAsync(WebSocket socket, Envelope envelope, RSA clientKey, CancellationToken token) =>
        SendAsync(socket, ConsoleEncryption.Encrypt(JsonSerializer.SerializeToUtf8Bytes(envelope, Json), clientKey), token);

    private sealed record Envelope(string From, string To, string Type, string MessageId, string? Payload, string? ErrorMessage);
    private sealed record AuthPayload(string Token, string PublicKey, int ProtocolVersion);
    private sealed record ControlResponse(bool Success);
}
