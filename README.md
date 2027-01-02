# Home-Lab Backup Manager
Lightweight, self-hosted web UI & scheduler for managing **restic** local backups and **rclone** off-site mirrors to **Proton Drive**.

This was primarily built for my own Linux (Ubuntu) home-lab, but can work for your own home-labs as well. Primarily runs with **ASP.NET Core Blazor (Interactive Server)**, **SQLite**, and **`pass`**.


## Features
- **How a Backup Works:** Every run executes in strict sequence...
    1) Per-job lock (long uploads can't run twice in a row).
    2) Mountpoint & marker-file safety guards.
    3) Optional pre-backup hook.
    4) Local `restic` backup/retention/prune.
    5) Off-site `rclone` Proton Drive mirror.
    6) Optional Proton trash cleanup.

- **Native C# Off-Site `rclone` Watchdog:** Monitors `rclone sync` stats in real time to detect stalled transfers or log silence past a configurable threshold. If such a stall occurs, the script will terminate the in-progress backup, and retry automatically with `--protondrive-replace-existing-draft=true` within a configurable attempt & time budget.

- **Proton Mirror is Serialized:** A global sync lock makes it so that multiple scheduled jobs runs their off-site mirror serially. This prevents the script from hitting Proton Drive's API rate limits.

- **Real-Time Web UI (SignalR):**
  - **Dashboard:** Job cards, status, next scheduled run, live watchdog telemetry, & manual **Run Now** / **Cancel** controls.
  - **Job Editor:** Per-service source paths, exclusions, mountpoint/marker guards with inline **Test Guards**, pre-backup hooks with **Test Hook**, and one-click Restic password generation (`pass`) + repo initialization.
  - **Run History & Logs:** Browse past runs, inspect phased execution logs, & view per-attempt `rclone-tryN` watchdog logs.
  - **Settings & Health:** Host dependency checks (`restic`, `rclone`, `gpg`, `pass`), GPG/pass decryption probe, timezone, & global rclone/watchdog tuning.

- **Plain-Text Logs & Single-File DB:** Config & run metadata live in SQLite (WAL mode) at `~/.local/share/home-lab-backup-manager/backups.db`, while execution logs remain plain text under `~/.local/share/home-lab-backup-manager/logs/<slug>/` for easy SSH inspection.


## Architecture & Tech Stack
- **Runtime & UI:** .NET 11 (ASP.NET Core + Blazor Interactive Server, vendored Bootstrap—no Node/JS build)
- **Database:** SQLite via Entity Framework Core
- **Scheduler:** Built-in `BackgroundService` + `Cronos`
- **Secrets:** `pass` (standard Unix password store) backed by `gpg`; secrets are passed to child processes via ENV VARs or `stdin`.


## Prerequisites (Linux Host)
Install and configure these tools under the user account that will run the service:

- `restic`
- `rclone` (with your Proton Drive remote configured, e.g., `proton:`)
- `gpg` & `pass` (initialized with a GPG key that can decrypt non-interactively for unattended scheduled runs, and your rclone config password stored in `pass`, e.g., `rclone/config-pass`)
- `.NET 11 SDK` (only required if building from source; not needed for GitHub Release binaries)


## Installation
### Option A: Pre-Built Release (Recommended)
Download the latest `linux-x64` tarball (self-contained, no .NET runtime required) from the [Releases](https://github.com/recommendestimator/Home-Lab-Backup-Manager/releases) page:

```bash
mkdir -p ~/home-lab-backup-manager/app
tar -xzf home-lab-backup-manager-v1.0.2-linux-x64.tar.gz -C ~/home-lab-backup-manager/app
```

### Option B: Build from Source
```bash
git clone https://github.com/recommendestimator/Home-Lab-Backup-Manager.git
cd Home-Lab-Backup-Manager
dotnet publish HomeLabBackupManager -c Release -o ~/home-lab-backup-manager/app
```


## Running as a `systemd --user` Service    
Running as a **user-level** unit keeps `pass`, `~/.gnupg`, `~/.config/rclone`, and rootless Podman accessible without `sudo` stripping ENV VARs.

### 1. Create `~/.config/systemd/user/home-lab-backup-manager.service`:
   ```ini
   [Unit]
   Description=Home-Lab Backup Manager
   After=network-online.target
   Wants=network-online.target

   [Service]
   Type=simple
   WorkingDirectory=%h/home-lab-backup-manager/app
   ExecStart=%h/home-lab-backup-manager/app/HomeLabBackupManager
   Environment=ASPNETCORE_ENVIRONMENT=Production
   Environment=ASPNETCORE_URLS=http://127.0.0.1:5022
   Environment=HOME=%h
   Environment=PATH=%h/.local/bin:/usr/local/bin:/usr/bin:/bin
   Restart=on-failure
   RestartSec=5

   [Install]
   WantedBy=default.target
   ```

### 2. Enable linger (so scheduled backups keep running across reboots without an interactive login) and start the service:
   ```bash
   sudo loginctl enable-linger "$USER"
   systemctl --user daemon-reload
   systemctl --user enable --now home-lab-backup-manager.service
   systemctl --user status home-lab-backup-manager.service --no-pager
   ```

### 3. Verify the health endpoint:
   ```bash
   curl -s http://127.0.0.1:5022/api/health | jq .
   ```


## Reverse Proxy & Security Note
> **As of right now (V1), there's NO built-in authentication.** Keep the app bound to localhost (`127.0.0.1:5022`), & expose it only over a private network (such as Tailscale or WireGuard) behind a reverse proxy. Forwarded headers (`UseForwardedHeaders`) are enabled out of the box.

I personally use Caddy to configure my reverse-proxy. This is what my `Caddyfile` looks like for this service:

```caddyfile
...

backups.example.com {
    reverse_proxy http://127.0.0.1:5022
}
```

## First-Time Setup
1. Open the web UI & go to **Settings & Health (`/settings`)**. Firstly, confirm that all 4 tools (`restic`, `rclone`, `gpg`, `pass`) show green, verify your `rclone/config-pass` probe succeeds, and set your timezone (if needed).

2. Click **+ New Backup Job (`/jobs/new`)**:
   - Configure your source path, exclusions, mountpoint/marker safety guards, & optional pre-backup hook (e.g., database dump or some sorta dump freshness check).
   - Click **Generate Password in `pass` & Initialize Repo** and **immediately save a copy of the Restic repository password off-server** (e.g., in an external password manager). Without it, encrypted backups cannot be restored.
   - Run **Test Guards** and **Test Hook**, then save and trigger a manual **Run Now** before enabling the cron schedule.

> **Trash Cleanup Note:** Enabling **Run Proton Cleanup** executes `rclone cleanup proton:` after each successful sync, which permanently empties **all** of Proton Drive's trash, not just backup files.


## Restoring Data
All local and remote repos are standard Restic repositories, therefore you do not need this app to be running to restore:

```bash
# Restore from local repository
export RESTIC_REPOSITORY="/path/to/local/restic-repo"
export RESTIC_PASSWORD_COMMAND="pass show restic/<job-pass>"
restic snapshots
restic restore latest --target /tmp/restore

# Restore directly from Proton Drive
export RESTIC_REPOSITORY="rclone:proton:Backups/<service>/restic-repo"
export RESTIC_PASSWORD_COMMAND="pass show restic/<job-pass>"
export RCLONE_CONFIG_PASS="$(pass show rclone/config-pass)"
restic snapshots
restic restore latest --target /tmp/restore
```


## Data & Log Locations
| Path | Contents |
| :--- | :--- |
| `~/.local/share/home-lab-backup-manager/backups.db` | SQLite database (jobs, run history, settings) |
| `~/.local/share/home-lab-backup-manager/logs/<slug>/run-*.log` | Execution logs per run |
| `~/.local/share/home-lab-backup-manager/logs/<slug>/watchdog-logs/run-*/` | Within each run, each per-attempt `rclone` logs (`rclone-tryN-*.log`) |


## API Documentation
XML documentation is enabled in `HomeLabBackupManager.csproj`, and [DocFX](https://dotnet.github.io/docfx/) config lives under `docs/`. To build and browse the generated C# API docs locally:

```bash
dotnet tool install -g docfx
docfx docs/docfx.json --serve
```

Then open `http://localhost:8080`.

## License
MIT