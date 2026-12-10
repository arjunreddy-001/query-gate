# Single-Command Installation and In-App Updates

Query Gate provides a Dokploy-style single-command installer for Linux servers and a SuperAdmin-only in-app update workflow with automatic Maintenance Mode management.

## 1. Single-Command Installation

Run on a fresh Ubuntu, Debian, or Linux server (`x86_64` or `arm64`) with root or `sudo` access:

```bash
curl -sSL https://raw.githubusercontent.com/arjunreddy-001/query-gate/main/scripts/install.sh | sudo bash
```

### Non-Interactive Installation with Custom Domain (Automatic HTTPS)

Point your domain's DNS `A` record to the server first, then run:

```bash
curl -sSL https://raw.githubusercontent.com/arjunreddy-001/query-gate/main/scripts/install.sh | sudo bash -s -- --domain querygate.example.com --yes
```

### Installer Flags

| Flag | Purpose | Default |
| --- | --- | --- |
| `--domain <host>` | Enables bundled Caddy reverse proxy on ports 80/443 with Let's Encrypt HTTPS | (disabled) |
| `--port <port>` | Host HTTP port when no reverse proxy is enabled | `5176` |
| `--version <tag>` | Specific release tag to install (for example `0.1.0`) | `latest` |
| `--dir <path>` | Target directory for `compose.yaml` and `.env` | `/opt/query-gate` |
| `--no-proxy` | Skip Caddy prompt and bind HTTP port only | (auto prompt if TTY) |
| `--upgrade` | Pull updated images and recreate containers via CLI | - |
| `--uninstall` | Stop containers while keeping database and key volumes | - |
| `--purge` | Remove volumes as well when combined with `--uninstall` | - |

### What the Installer Provisions

1. Installs Docker Engine and Docker Compose v2 if not already present.
2. Creates `/opt/query-gate` and generates unique cryptographic secrets in `/opt/query-gate/.env` (`chmod 600`): `DB_PASSWORD`, `ENCRYPTION_KEY`, `JWT_KEY`, and `UPDATER_TOKEN`.
3. Starts the Compose stack (`deploy/compose.prod.yaml`):
   - `querygate-postgres`: PostgreSQL 17 with persistent `postgres-data` volume.
   - `query-gate`: Query Gate application with `data-protection-keys` volume and automatic startup migrations.
   - `querygate-updater`: Internal-only sidecar that holds `/var/run/docker.sock` so the main web app never mounts the Docker socket directly.
   - `querygate-caddy` (optional `proxy` profile): Automatic TLS termination and WebSocket proxying for Blazor Server.
4. Waits for `/health` to report healthy and prints the `/Account/Setup` URL to create the initial root `SuperAdmin` account.

## 2. In-App Updates (SuperAdmin Only)

Navigate to **Platform -> Platform settings -> Platform Updates** (`/platform/settings?tab=updates`) as a `SuperAdmin`.

### Immediate Updates

1. Click **Check for updates** (or pick an available release from GitHub Releases).
2. Select **Update Now** and optionally customize the maintenance screen message.
3. Confirm the update:
   - Query Gate automatically enables **Maintenance Mode** (`Platform:MaintenanceMode = true`) with your updating message. Connected non-SuperAdmin users see the maintenance screen and query execution is blocked while SuperAdmins retain access.
   - The `querygate-updater` sidecar pulls `ghcr.io/arjunreddy-001/query-gate:<version>`, updates `QUERYGATE_VERSION` in `/opt/query-gate/.env`, and recreates the `query-gate` container.
   - On startup, the new container applies any EF Core migrations (`MigrateAsync`), verifies its version, marks the update `Succeeded`, and **automatically disables Maintenance Mode**.
   - If the new container fails its health check within 90 seconds, the sidecar rolls back to the previous image tag, logs the failure, and disables Maintenance Mode automatically.

### Scheduled Updates

1. Select a target release and switch to **Schedule Update**.
2. Choose a future date/time (entered in your local timezone, stored in UTC) and customize the scheduled banner message and maintenance message.
3. Click **Schedule Update**:
   - While waiting for the scheduled time, Query Gate displays a non-blocking **Scheduled Maintenance** banner across the application (and on `/Account/Login`) so users know downtime is coming without interrupting active work.
   - You can cancel a pending update at any time from `/platform/settings?tab=updates`.
   - When the scheduled timestamp arrives, `PlatformUpdateWorker` automatically enables Maintenance Mode, starts the sidecar update, and disables Maintenance Mode once the new container boots.

## 3. Manual Upgrades and Troubleshooting

- **Manual deployment modes** (local `dotnet run`, IIS, Azure App Service, systemd, or Compose without `querygate-updater`): `/platform/settings?tab=updates` displays upgrade release checks and notes in read-only mode. Upgrade manually with:
  ```bash
  cd /opt/query-gate
  docker compose pull && docker compose up -d
  ```
- **Inspect sidecar logs**:
  ```bash
  docker compose -f /opt/query-gate/compose.yaml -p querygate logs -f querygate-updater
  ```
- **Audit trail**: Every `SystemUpdateScheduled`, `SystemUpdateCancelled`, `SystemUpdateStarted`, `SystemUpdateCompleted`, and `SystemUpdateFailed` event is recorded in **Platform Audit** (`/platform/audit`).
