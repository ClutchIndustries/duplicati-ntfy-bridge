# Duplicati ntfy bridge

Enroll a Duplicati Server or TrayIcon instance through **Connect to Console** to send backup results to a self-hosted ntfy topic. The bridge provisions Duplicati's built-in JSON reporting URL at enrollment. It maintains the console connection for authentication and heartbeats. Alerts include the configured instance name and backup name. Warnings and failures have higher priority than successful runs.

## Deploy in Coolify

Create a Git-based **Docker Compose** application using `/compose.yml`. Under **Domains**, assign `https://duplicati.app.clutchfrontier.com:8080` to `bridge`. The suffix routes the proxy to container port 8080. Set `BRIDGE_PUBLIC_URL` to the external HTTPS origin if you use a different domain. [Coolify Docker Compose documentation](https://coolify.io/docs/applications/builds/docker-compose)

Set `NTFY_TOKEN` in Coolify's **Environment Variables** to the access token for an ntfy user with permission to publish to `NTFY_TOPIC`. The ntfy origin and topic are configurable through `NTFY_URL` and `NTFY_TOPIC`. [ntfy access tokens](https://docs.ntfy.sh/config/#access-tokens)

### Console key storage

The bridge generates its RSA private key as `console.pem` in the `console-key` Docker volume on first startup and reuses it on redeploy. Keep the volume when recreating the container. To preserve an existing Console identity when moving to a new volume, restore the original PEM at `BRIDGE_CONSOLE_KEY_PATH` before starting the bridge. Give the container user ownership and mode `0600`. A key previously stored as base64 must be decoded back to PEM when restoring it.

### Configure client keys

Add one runtime variable named `DUPLICATI_CLIENT_<NAME>` per Duplicati instance. Generate a unique key for each with `openssl rand -hex 32` and paste it as the variable value. The name suffix can be 1–63 uppercase letters, digits, or underscores and starts with a letter or digit. The bridge lowercases the suffix and converts underscores to hyphens, so `DUPLICATI_CLIENT_FILE_SERVER` appears as `file-server` in notifications.

For plain Docker Compose, export the runtime values in the shell and add a pass-through entry for each client under `services.bridge.environment` in `compose.yml` or a Compose override. [Docker Compose environment variables](https://docs.docker.com/compose/how-tos/environment-variables/set-environment-variables/)

```yaml
services:
  bridge:
    environment:
      DUPLICATI_CLIENT_FILE_SERVER: ${DUPLICATI_CLIENT_FILE_SERVER:?}
      DUPLICATI_CLIENT_ARCHIVE: ${DUPLICATI_CLIENT_ARCHIVE:?}
```

The proxy must forward WebSocket upgrades and omit `Authorization` headers and query strings from request logs because they can contain credentials. If you configure an HTTP health check, use `GET /remotecontrol/certificates` on the container port.

## Enroll Duplicati

For an instance with locally managed backup jobs, open Duplicati's **Settings → Connect to Console** and paste the enrollment URL. Replace `<api-key>` with the client's key from Coolify or Compose. Applying enrollment settings can remove backup jobs managed by another Console.

```text
https://duplicati.app.clutchfrontier.com/remotecontrol/register?token=<api-key>
```

For manual setup, POST to the enrollment URL and set `send-http-json-urls` in Duplicati to the returned `settings.reportingurl`. That URL puts the report token in the username field with an empty password. Duplicati 2.4.1.2 sends it using HTTP Basic authentication. Clients that lack Basic support can use `https://<bridge>/reports?token=<report-token>`. The bridge derives the report token from the enrollment key. [Duplicati report sender source](https://github.com/duplicati/duplicati/blob/v2.4.1.2_stable_2026-11-30/Duplicati/Library/Modules/Builtin/SendHttpMessage.cs#L326-L348)

Leave `send-http-level` at `all` to receive successful and failed reports. Subscribe to the ntfy topic and run a backup to confirm delivery. To revoke a client, remove its variable and redeploy. To rotate its key, replace the value, redeploy, and re-enroll the client or replace its manually configured report URL.
