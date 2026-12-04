# Duplicati ntfy bridge

Enroll a Duplicati Server or TrayIcon instance through **Connect to Console** to send backup results to a self-hosted ntfy topic. The bridge provisions Duplicati's built-in JSON reporting URL at enrollment. It maintains the console connection for authentication and heartbeats. Alerts include the configured instance name and backup name. Warnings and failures have higher priority than successful runs.

## Deploy in Coolify

On the Docker host, create the configuration directory and generate a persistent console key once. Generate a unique token for each Duplicati instance.

```bash
sudo install -d -m 0700 /data/duplicati-ntfy-bridge
sudo openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 \
  -out /data/duplicati-ntfy-bridge/console.pem
openssl rand -hex 32
```

Save `appsettings.Production.json` in the same directory. Add one entry under `Instances` for each Duplicati instance. IDs use lowercase letters, digits and hyphens. Omit `Ntfy.Token` if the topic allows anonymous publishing.

```json
{
  "Bridge": {
    "Instances": {
      "fileserver": {
        "DisplayName": "File Server",
        "Token": "REPLACE_WITH_UNIQUE_HEX_TOKEN"
      }
    }
  },
  "Ntfy": {
    "Token": "REPLACE_WITH_NTFY_PUBLISH_TOKEN"
  }
}
```

Grant the container's non-root user read access to both files.

```bash
sudo chown 1654:1654 /data/duplicati-ntfy-bridge/{console.pem,appsettings.Production.json}
sudo chmod 0400 /data/duplicati-ntfy-bridge/{console.pem,appsettings.Production.json}
```

In Coolify, create a Git-based **Docker Compose** application using `/compose.yml`. Under **Domains**, assign `https://duplicati.app.clutchfrontier.com:8080` to the `bridge` service. The `:8080` suffix tells Coolify which internal port to use. Duplicati connects over HTTPS on port 443. Set `NTFY_TOPIC` if you use a topic other than `backup-alerts`, or `BRIDGE_CONFIG_DIR` if you stored the files in a different host directory. Deploy after DNS points to the Coolify proxy. [Coolify Docker Compose documentation](https://coolify.io/docs/applications/builds/docker-compose)

The proxy must forward WebSocket upgrades and omit query strings from request logs because enrollment and report URLs contain credentials. If you configure an HTTP health check, use `GET /remotecontrol/certificates` on the container port.

## Enroll Duplicati

For an instance with locally managed backup jobs, open Duplicati's **Settings → Connect to Console** and enter its enrollment URL. Use a client that applies settings from the registration response. See the [Duplicati 2.4.1.2 registration source](https://github.com/duplicati/duplicati/blob/v2.4.1.2_stable_2026-11-30/Duplicati/WebserverCore/Services/RemoteControllerRegistrationService.cs).

```text
https://duplicati.app.clutchfrontier.com/remotecontrol/register/fileserver?token=<fileserver-token>
```

In Duplicati, leave `send-http-level` at `all` to receive both successful and failed reports. Subscribe to the ntfy topic and run a backup to confirm delivery. For an older or already Console-managed client, configure `send-http-json-urls` in its advanced options using the `settings.reportingurl` value from the authenticated enrollment endpoint. Applying enrollment settings can remove backup jobs managed by another Console. See [Duplicati HTTP notifications](https://docs.duplicati.com/monitoring-and-notifications/sending-reports-via-email/sending-http-notifications).

To revoke access for an instance, remove it from the configuration file and redeploy. To rotate a token, replace it, redeploy, and re-enroll the instance. Duplicati handles retrying a failed HTTP delivery according to its reporting settings, and a retry can produce a duplicate notification.
