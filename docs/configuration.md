# Configuration

## Self-update

The dashboard checks GitHub for a newer `main` revision and offers an in-app update button. Applying it launches `tools\open-elevated-update.ps1` (a Windows administrator prompt appears; services restart automatically when the update finishes).

```json
{
  "Update": {
    "Repository": "TrapEmAll/HomeDashboard",
    "Branch": "main",
    "CheckIntervalMinutes": 30
  }
}
```

Set `CheckIntervalMinutes` to `0` to disable the automatic check. Builds carry the source revision in `build-info.json`, written by `tools\publish-windows.ps1` (from git, or by the updater when it downloads the source zip).

## API service cards

`src/HomeDashboard.Api/appsettings.json` contains the dashboard cards:

```json
{
  "Dashboard": {
    "Services": [
      {
        "Id": "plex",
        "Name": "Plex",
        "Description": "Media server",
        "Url": "http://server-pc:32400/web",
        "HealthUrl": "http://server-pc:32400/identity",
        "RestartEnabled": false
      }
    ]
  }
}
```

Use stable lowercase IDs because restart commands and agent Windows-service mappings target those IDs.

## Service integrations

Each service supports a `Kind` value. `Generic` uses only `HealthUrl`; first-class integrations use their native APIs and show metric chips in the dashboard.

Supported kinds:

- `Plex`
- `Sonarr`
- `Radarr`
- `Lidarr`
- `Readarr`
- `Prowlarr`
- `Bazarr`
- `qBittorrent`
- `SABnzbd`
- `Jellyfin`
- `GameServer`
- `FileShare`
- `Generic`

Example *arr app:

```json
{
  "Id": "radarr",
  "Name": "Radarr",
  "Kind": "Radarr",
  "Description": "Movie library automation",
  "Url": "http://server-pc:7878",
  "HealthUrl": "http://server-pc:7878/ping",
  "ApiKey": "radarr-api-key",
  "RestartEnabled": false
}
```

If an *arr API key is omitted, HomeDashboard falls back to the configured `HealthUrl`. With an API key, *arr checks include version, OS, health issue count, and queue count when those endpoints are available.

The Operations **Media** view also uses configured API keys to combine Sonarr, Radarr, Lidarr, Readarr, and Prowlarr into one control surface. It loads instance versions, health warnings, active import queues, recent history, missing-media totals, and the Sonarr/Radarr release calendar. Sonarr, Radarr, Lidarr, and Readarr expose controls to refresh monitored downloads and launch a confirmed search for all monitored missing media. API keys stay in the API configuration and are never returned to the browser.

Example Plex:

```json
{
  "Id": "plex",
  "Name": "Plex",
  "Kind": "Plex",
  "Description": "Media server",
  "Url": "http://server-pc:32400/web",
  "ApiKey": "optional-plex-token",
  "RestartEnabled": false
}
```

Example download clients:

```json
{
  "Id": "qbittorrent",
  "Name": "qBittorrent",
  "Kind": "qBittorrent",
  "Description": "Torrent download client",
  "Url": "http://server-pc:8080",
  "RestartEnabled": false
}
```

```json
{
  "Id": "sabnzbd",
  "Name": "SABnzbd",
  "Kind": "SABnzbd",
  "Description": "Usenet download client",
  "Url": "http://server-pc:8085",
  "ApiKey": "optional-sabnzbd-api-key",
  "RestartEnabled": false
}
```

## Authentication and secrets

Browser users sign in through `/auth/login` with `Security:DashboardPassword` or `Security:DashboardPasswordHash`. The first-run setup UI writes `appsettings.Local.json` with a password hash and generated API keys when you leave key fields blank. Restart the API after saving setup so all new values are loaded.

After first-run setup, authenticated users can open the gear menu to manage the default agent, service cards, integration keys, restart-control flags, and custom RSS or podcast feeds. The editor never returns stored API keys to the browser. A blank key preserves the saved value; **Clear saved key** explicitly removes it. Changes are written atomically to `appsettings.Local.json`, preserve dashboard and agent credentials plus session settings, and take effect after the API service restarts.

The **Custom feeds** tab accepts standard OPML 1.0 and 2.0 subscription exports up to 2 MB. Feed outlines with HTTP or HTTPS `xmlUrl` values are imported; `title` or `text` supplies the feed name, `htmlUrl` supplies the provider page, and nested folder names become categories. Repeated URLs, invalid URLs, DTDs, and external entities are rejected or skipped. Imports remain an unsaved preview until **Save changes** is selected.

Use machine names or LAN addresses that are reachable from the PC running the API. `localhost` always means the API PC, not the computer viewing the dashboard in a browser.

Dashboard automation can still call dashboard endpoints with `X-HomeDashboard-Key: Security:DashboardApiKey`. Agent write/poll endpoints use `Security:AgentApiKey`.

API settings:

```json
{
  "Security": {
    "DashboardApiKey": "replace-with-a-dashboard-key",
    "AgentApiKey": "replace-with-a-different-agent-key",
    "DashboardPassword": "replace-with-a-browser-password",
    "DashboardPasswordHash": ""
  }
}
```

Agent settings:

```json
{
  "Agent": {
    "DashboardApiUrl": "http://dashboard-pc:5000",
    "ApiKey": "replace-with-the-agent-key"
  }
}
```

Use different dashboard and agent keys. The dashboard key can read normal dashboard endpoints; the agent key is accepted only for snapshot and command endpoints.

For deployed web builds served by the API executable, no frontend secret is needed. For Vite local development, set `VITE_API_BASE_URL` only when the API is on another origin.

## Persistence

The API stores latest agent snapshots, rolling history, queued command state, and restart audit history in `Dashboard:DataPath`.

Personal command-center data is stored beside that file as `homedashboard-command-center.json`. The Windows publisher and updater preserve the entire containing `data` directory. Dashboard backup exports include command-center data and non-secret connector settings; connector secrets and household password hashes stay local during restore.

```json
{
  "Dashboard": {
    "DataPath": "data/homedashboard-state.json",
    "AgentHistoryLimit": 120,
    "NetworkProbeTarget": "",
    "NetworkProbeIntervalSeconds": 30,
    "HostDetailRefreshSeconds": 60
  }
}
```

The API host samples every active physical network interface for receive/send bandwidth, packets per second, link speed, errors, and discarded packets. It also runs a non-blocking four-packet quality probe at the configured interval. An empty `NetworkProbeTarget` automatically uses the active IPv4 default gateway, which measures LAN quality; set a hostname or IP such as `1.1.1.1` to include the upstream internet path. The interval is constrained to 10-300 seconds.

Disk, process, and pending-reboot details are reused for `HostDetailRefreshSeconds` (15-300 seconds, 60 by default). CPU, memory, bandwidth, packet rates, and service health remain live. This avoids repeatedly enumerating every Windows process during normal dashboard refreshes.

## RSS feeds

HomeDashboard includes a recommended catalog of technology, development, infrastructure, cybersecurity, and podcast feeds. Recommended podcast entries use official RSS for new episodes and include a Spotify discovery link. Disable the catalog while keeping only your own feeds with `Dashboard:IncludeRecommendedFeeds` set to `false`.

The intelligence reader supports combined text, content type, topic, source, age, read-state, and saved-item filters with newest, oldest, source, and title sorting. Read, saved, hidden, layout, and density state is local to each browser. Podcast feeds can expose episode artwork, duration, and audio enclosures for inline playback; unsupported feeds retain their normal episode-page link.

Feed downloads are cached for ten minutes and limited to four concurrent requests. HomeDashboard sends ETag and Last-Modified validators on later refreshes and retains each feed's previous successful items if that source is temporarily unavailable.

Add custom feeds under `Dashboard:NewsFeeds`:

```json
{
  "Name": "Ars Technica",
  "Url": "https://feeds.arstechnica.com/arstechnica/index",
  "Kind": "Article",
  "Category": "Technology"
}
```

Custom podcast feed:

```json
{
  "Name": "Example Security Show",
  "Url": "https://example.com/podcast.xml",
  "Kind": "Podcast",
  "Category": "Cybersecurity",
  "ProviderUrl": "https://open.spotify.com/search/Example%20Security%20Show"
}
```

Supported `Kind` values are `Article` and `Podcast`. The intelligence stream searches title, summary, source, and category, and can also filter by kind and topic. Feed results are cached for ten minutes; failed refreshes retain the previous successful items.

## Web API URL

For local development with Vite, requests proxy to `http://localhost:5000`. For deployed environments, set:

```text
VITE_API_BASE_URL=https://your-dashboard-api
```

## Agent services

`src/HomeDashboard.Agent/appsettings.json` defines Windows services the agent should observe and optionally restart:

```json
{
  "Agent": {
    "AgentId": "server-pc",
    "WindowsServices": [
      {
        "Id": "plex",
        "DisplayName": "Plex Media Server",
        "ServiceName": "Plex Media Server",
        "RestartEnabled": false
      }
    ]
  }
}
```

The API uses `Dashboard:DefaultAgentId` to decide which agent snapshot should drive dashboard system stats and where restart commands should be queued. A restart command requires browser confirmation and only runs when both the API service card and the agent service entry have `RestartEnabled: true`.

Machine-level controls are separately disabled by default. To allow lock, sleep, restart, or shutdown requests from an Administrator profile, set this only on the target agent:

```json
{
  "Agent": {
    "MachineActionsEnabled": true
  }
}
```

Every power action requires a second confirmation in the dashboard and is written to command-center activity. Leave this setting disabled when the dashboard is exposed outside a trusted network.

Saving first-run setup synchronizes the generated agent key and default agent ID into the packaged agent's `appsettings.Local.json`. The Windows installer repeats this synchronization during installs and updates while preserving other agent settings. The agent watches this local file for changes, so credential corrections do not require republishing the executable.

Fresh agent snapshots supply CPU, memory, disks, uptime, operating system, reboot state, network rates, and top-process telemetry. If the selected agent has not reported for two minutes, the dashboard marks it stale and uses telemetry collected by the API host instead of displaying an old snapshot indefinitely.

## Alerts, audit, and live updates

The dashboard includes active alerts for offline/degraded services, stale agents, and disks above 90% usage. Restart queue/rejection/completion records appear in the audit panel and are also available from `GET /api/audit`.

The browser subscribes to `GET /api/events` for server-sent dashboard updates and keeps polling as a fallback.

Live snapshots are emitted every 30 seconds and shared server-side for five seconds to collapse simultaneous requests. The browser does not run fallback polling while the event stream is healthy, suspends dashboard and operations refreshes in hidden tabs, deduplicates overlapping requests, and reconnects after network recovery. Operations snapshots are shared for ten seconds and action endpoints invalidate that cache immediately. JSON responses use fast Brotli or gzip compression, hashed web assets receive immutable cache headers, and outbound integration clients reuse pooled connections.

## Windows package

Create the executable package with:

```powershell
powershell -ExecutionPolicy Bypass -File tools/publish-windows.ps1
```

Run `outputs/HomeDashboard-Windows/api/HomeDashboard.Api.exe` for the dashboard/API and `outputs/HomeDashboard-Windows/agent/HomeDashboard.Agent.exe` on the services PC. The optional installer scripts in `outputs/HomeDashboard-Windows/tools` create Windows services for those executables. `install-homedashboard.ps1` wraps both service installers.
