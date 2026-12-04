# Duplicati ntfy bridge

Enroll a Duplicati Server or TrayIcon instance through **Connect to Console** to send registration and backup notifications to a self-hosted ntfy topic. The bridge provisions Duplicati's JSON report and activity URLs at enrollment. It maintains the console connection for authentication and heartbeats. Notifications include the configured instance name and, for backup reports, the backup name. Backup starts and successes use low priority, failures use urgent priority, and registrations, warnings, and interruptions use default priority.

Backup starts also appear in the bridge's console log. Successful backups include the size of the local files Duplicati examined and the total size of known backup volumes at the destination in both ntfy and the console log.

## Deploy in Coolify

Create a Git-based **Docker Compose** application using `/compose.yml`. Under **Domains**, assign `https://duplicati.app.clutchfrontier.com:8080` to `bridge`. The suffix routes the proxy to container port 8080. Set `BRIDGE_PUBLIC_URL` to the external HTTPS origin if you use a different domain. [Coolify Docker Compose documentation](https://coolify.io/docs/applications/builds/docker-compose)

Set `NTFY_TOKEN` in Coolify's **Environment Variables** to the access token for an ntfy user with permission to publish to `NTFY_TOPIC`. The ntfy origin and topic are configurable through `NTFY_URL` and `NTFY_TOPIC`. [ntfy access tokens](https://docs.ntfy.sh/config/#access-tokens)

### Console key storage

The bridge generates its RSA private key as `console.pem` in the `console-key` Docker volume on first startup and reuses it on redeploy. Keep the volume when recreating the container. To preserve an existing Console identity when moving to a new volume, restore the original PEM at `BRIDGE_CONSOLE_KEY_PATH` before starting the bridge. Give the container user ownership and mode `0600`. A key previously stored as base64 must be decoded back to PEM when restoring it.

### Configure client keys

Use the Coolify terminal to create or edit `/app/config/clients.yml` in the writable `client-config` volume. The bridge logs detected changes and reloads the file automatically. If the file is missing or invalid, the bridge stays running and registration, backup reporting, and new Console connections return HTTP 503 with the configuration error until it is corrected. Keep `/remotecontrol/certificates` as the container health check. [Coolify volume mounts](https://coolify.io/docs/core/persistent-storage/storage-mounts/volume-mounts)

List each instance under `clients`. Names appear in notifications and must start with a lowercase letter or digit, with up to 63 lowercase letters, digits, and hyphens. Generate each `key` with `openssl rand -hex 32`.

```yaml
clients:
  file-server:
    key: "replace-with-a-64-character-lowercase-hex-key"
    local-password: 'replace-with-a-unique-password'
```

`local-password` is optional and sets the client's local web UI password. Quote passwords with special characters and keep the file private. Duplicati must allow remote API control for this update. The bridge applies it on the first connection after bridge startup and whenever a new password is loaded for a connected client. A successful update signs out existing web UI sessions. Removing the field leaves the client's current password in place. [Duplicati password handling](https://github.com/duplicati/duplicati/blob/v2.4.1.2_stable_2026-11-30/Duplicati/WebserverCore/Services/Settings/SettingsService.cs#L104-L113)

The proxy must forward WebSocket upgrades and omit `Authorization` headers and query strings from request logs because they can contain credentials. If you configure an HTTP health check, use `GET /remotecontrol/certificates` on the container port.

## Enroll Duplicati

For an instance with locally managed backup jobs, open Duplicati's **Settings → Connect to Console** and paste the enrollment URL. Replace `<api-key>` with the client's key from `clients.yml`. Duplicati replaces Console-managed settings when it applies updates and can remove jobs managed by another Console.

```text
https://duplicati.app.clutchfrontier.com/remotecontrol/register?token=<api-key>
```

After each bridge start, enrolled clients receive updated reporting URLs when their Console connection reconnects. The bridge retries on a later connection if Duplicati has yet to acknowledge the update. [Duplicati Console settings handler](https://github.com/duplicati/duplicati/blob/v2.4.1.2_stable_2026-11-30/Duplicati/WebserverCore/Services/RemoteControllerHandler.cs#L122-L162)

The Duplicati web client's **Connected** status opens the bridge's public `/app/machines` page. It lists configured clients, their last Console heartbeat, and the completion time and reported local and remote sizes of their latest backup. Timestamps use UTC. The bridge keeps this history in memory until restart. [Duplicati dashboard link source](https://github.com/duplicati/ngclient/blob/f70899cbfdc51b3aacf912df664aa19cdcb5cf1b/projects/ngclient/src/app/settings/remote-control/remote-control.state.ts#L288-L307)

For manual setup, POST to the enrollment URL and set `send-http-json-urls` in Duplicati to the returned `settings.reportingurl`. That URL puts the report token in the username field with an empty password. Duplicati 2.4.1.2 sends it using HTTP Basic authentication. Clients that lack Basic support can use `https://<bridge>/reports?token=<report-token>`. The bridge derives the report token from the enrollment key. [Duplicati report sender source](https://github.com/duplicati/duplicati/blob/v2.4.1.2_stable_2026-11-30/Duplicati/Library/Modules/Builtin/SendHttpMessage.cs#L326-L348)

For backup-start alerts on a manually configured client, set `http-report-status-url` in Duplicati to the returned `settings.activityurl`. Treat this URL as a credential. [Duplicati HTTP status reporting source](https://github.com/duplicati/duplicati/blob/v2.4.1.2_stable_2026-11-30/Duplicati/Library/Modules/Builtin/HttpReportStatus.cs#L360-L384)

Leave `send-http-level` at `all` to receive successful and failed reports. Subscribe to the ntfy topic and run a backup to confirm delivery. To revoke a client, remove its entry from `clients.yml`. To rotate its key, replace the value and re-enroll the client or replace its manually configured URLs.
