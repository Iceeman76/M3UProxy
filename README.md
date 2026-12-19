<div align="center">
  <img src="assets/m3uproxy-social-preview.png" alt="M3UProxy logo" width="1040" />
</div>

# M3U Proxy

M3U Proxy downloads IPTV playlists and EPG data through a headless browser and can expose the same provider through a local, Xtream-compatible proxy. It runs interactively in a terminal or in the background as a Windows service or a Linux systemd service.

M3U Proxy is a client-compatibility tool for IPTV sources that the user is **lawfully entitled and authorized to access through a proxy**. Some servers respond differently to browsers and other HTTP clients. M3U Proxy uses the configured browser for upstream requests and presents a conventional local HTTP endpoint to the IPTV player. Browser-based requests do not grant additional access rights or permission to bypass a provider's restrictions.

The application is not an IPTV service: it has no built-in channel catalogue, does not sell subscriptions or streaming rights, and does not itself authorize access to media. Provider URLs and access details are read from configuration maintained by the person deploying it. Any shared example configuration should contain fictional, non-working placeholders only.

> [!IMPORTANT]
> **For lawful and authorized use only.** M3U Proxy is a general-purpose software utility, **not an IPTV service**. Users must have all necessary rights and permissions to access, proxy, and play the content they configure, and must comply with applicable laws and provider terms. Illegal streaming, unauthorized redistribution, and circumvention of access or content protections are neither intended nor authorized by this project. **The user is responsible for their own configuration and use; the developer does not operate, verify, or control third-party IPTV services or the content they offer.** See [Legal use and responsibility](#legal-use-and-responsibility).

## What it does

M3U Proxy can download files or run as a proxy:

- **Download M3U files** downloads the configured M3U and XMLTV files through the configured headless browser.
- **Start proxy** starts a local HTTP server that behaves like the relevant parts of an Xtream server.

Proxy mode provides:

- Xtream authentication and API forwarding through the configured browser
- Movie and series category forwarding
- Movie, series, live, and timeshift stream forwarding
- HTTP Range forwarding for seeking and resuming VOD
- Rewriting of provider URLs to the configured local proxy address
- Local serving of previously downloaded M3U and XMLTV files
- Multiple provider sources, selected by their username and password
- A web dashboard with live traffic and file status, settings editing, and individual file refreshes
- Credential-safe console and rotating file logging

## Why a proxy is necessary

Some IPTV servers respond differently depending on the network client. A provider may return a valid response to Chrome while returning an empty or prematurely closed response to .NET, libcurl, mpv, or an IPTV application's internal HTTP client.

Downloading an M3U file through Chrome solves only the first part of that problem. A player may still make separate Xtream calls for movie categories, series categories, stream metadata, and EPG information. Playback also connects to the media URLs embedded in the playlist.

Proxy mode covers those additional requests:

```text
IPTV player
       |
       | HTTP to 127.0.0.1:5050
       v
M3U Proxy
   |          |
   |          +--> Downloaded M3U and XMLTV files
   |
   +--> Headless Chrome --> IPTV provider API and media
```

The IPTV player sees a normal local Xtream server. The upstream provider sees requests made by Chrome.

## Requirements

- Windows or Linux
- .NET 11 SDK to build from source, or .NET 11 ASP.NET Core Runtime to run a framework-dependent publish
- Google Chrome or Microsoft Edge installed
- Valid access to an IPTV provider
- An IPTV player that supports M3U or Xtream sources

The project targets `net11.0` and uses PuppeteerSharp to launch the configured installed browser. Google Chrome is the default; Microsoft Edge and an explicit browser executable path are also supported. The browser runs headless, so a desktop session is not required. Linux installations still need the browser's system libraries.

## Configuration

The repository includes an example at `M3UProxyApp/appsettings.json`. At runtime, the app reads `appsettings.json` beside the executable by default. `--config <path>` selects another file. Relative configuration paths resolve against the application directory.

Never publish a real configuration file containing provider credentials, whether they appear as separate settings or inside playlist URLs.

### Example

```json
{
  "browser": {
    "channel": "chrome",
    "executablePath": null
  },
  "proxy": {
    "listenUrl": "http://127.0.0.1:5050",
    "publicBaseUrl": "http://127.0.0.1:5050",
    "serveDownloadedFiles": true,
    "downloadMaxAgeMinutes": 60
  },
  "playlists": [
    {
      "name": "Example",
      "serverUrl": "http://provider.example:8080",
      "backupServerUrls": ["https://backup.provider.example"],
      "username": "USER",
      "password": "PASSWORD",
      "folder": "iptv"
    }
  ]
}
```

### Browser settings

The `browser` section applies to downloads, proxy requests, and automatic or manual download refreshes.

| Property | Default | Description |
| --- | --- | --- |
| `channel` | `chrome` | Installed browser channel: `chrome`, `chrome-beta`, `chrome-dev`, `chrome-canary`, `msedge`, `msedge-beta`, `msedge-dev`, or `msedge-canary`. Names are case-insensitive. The selected channel must be installed and available on the operating system. |
| `executablePath` | `null` | Optional path to a browser executable. When set, this overrides `channel`. Relative paths resolve against the selected configuration file's directory. |

For Microsoft Edge on Windows, set `"channel": "msedge"`. Chrome channels are found in their standard installation locations. Edge channels are found in standard installation locations on Windows and Linux; use `executablePath` for a custom installation or a Chromium executable. Browsers are not downloaded automatically.

For example, to select a specific executable on Linux:

```json
"browser": {
  "channel": "chrome",
  "executablePath": "/usr/bin/chromium"
}
```

Use **Reload settings** to apply browser changes in proxy mode. Restart the download-only service to apply changes there.

### Playlists

Each entry under `playlists` configures one source for downloading and proxying.

| Property | Description |
| --- | --- |
| `name` | The display name and filename stem. Use a valid filename and a distinct name for each playlist that shares a folder. |
| `serverUrl` | The upstream server address without a path. Include its port when required. The default M3U endpoint is `get.php?type=m3u_plus&output=ts`. |
| `logoUrl` | Optional absolute HTTP or HTTPS image URL for the playlist heading in the web interface. |
| `logoFile` | Optional filename of an uploaded playlist image. The editor sets this when saving an uploaded logo. |
| `backupServerUrls` | Optional ordered list of provider-supplied HTTP or HTTPS server addresses for the same account. Each address is an origin without a path, query, embedded credentials, or fragment. |
| `username`, `password` | The credentials M3U Proxy adds as query parameters to both endpoints. Each proxied playlist must have a unique username and password combination. |
| `m3u` | Optional custom M3U download endpoint. Use an absolute URL or a path relative to `serverUrl`. Full M3U URLs with embedded credentials also work. |
| `epg` | Defaults to `xmltv.php` when `serverUrl` is set. Use an absolute URL or a path relative to `serverUrl` to override it. Set it to `null` to skip downloading the guide. |
| `folder` | The destination directory for both files. Defaults to `iptv`. Relative directories resolve against the selected configuration file's directory. |

A playlist named `Example` saves `Example.m3u` and, when the XMLTV guide is enabled, `Example.xmltv`. Downloads run in parallel, create the destination directory as needed, and replace each file only after the download completes successfully.

On **Playlists**, choose a logo URL or upload a PNG, JPEG, or WebP image up to 1 MiB. **Save settings** stores uploaded images in a `logos` folder beside `appsettings.json` and writes only the filename to the configuration. Back up or move both together. Replacing or removing a logo leaves the old image file on disk.

### Proxy settings

| Property | Description |
| --- | --- |
| `listenUrl` | The HTTP address Kestrel listens on for both IPTV requests and the web interface. The default restricts access to the current computer. |
| `publicBaseUrl` | The address written into playlists and Xtream login responses. This is the address the IPTV player must be able to reach. |
| `serveDownloadedFiles` | When `true`, M3U and XMLTV responses come from the local cache. When `false`, these requests go upstream through the configured browser. |
| `downloadMaxAgeMinutes` | With local serving enabled, a GET for an M3U or a configured XMLTV guide refreshes all configured downloads when any file is missing or has reached this age. Defaults to `60`. |
| `metadataCache.enabled` | Cache successful Xtream movie and series details in memory and on disk. Defaults to `true`. |
| `metadataCache.folder` | Cache directory. Defaults to `cache` next to the active `appsettings.json`. Relative paths are resolved from the directory containing the active configuration file. |
| `metadataCache.maxSizeMiB` | Shared size limit for stored metadata across all playlists. Defaults to `32`. |
| `metadataCache.maxAgeMinutes` | Default cache lifetime. Defaults to `15`. |

The **Proxy → Metadata cache** panel shows current usage, the number of cached movies and series, and how long ago the newest and oldest entries were stored. Expand **Cached titles** to see each item's name or ID, type, playlist, and age. Use **Clear cache** there to remove stored movie and series details from memory and disk.

### Access from another device

The default configuration listens only on `127.0.0.1`, which is appropriate when the player runs on the same computer.

For a player on another device, use settings similar to:

```json
{
  "proxy": {
    "listenUrl": "http://0.0.0.0:5050",
    "publicBaseUrl": "http://192.168.1.50:5050"
  }
}
```

Replace `192.168.1.50` with the computer's LAN address. A Windows Firewall rule may also be required. Binding to all interfaces makes the proxy reachable from the network, so it should only be used on a trusted LAN.

## Building

From the repository root:

```powershell
dotnet restore M3UProxy.slnx
dotnet build M3UProxy.slnx
```

## Running

Start the application without arguments to open the menu:

```powershell
dotnet run --project M3UProxyApp
```

The menu offers:

1. `Download M3U files`
2. `Start proxy`
3. `Register as Windows service` (Windows only)

The modes can also be selected directly:

```powershell
dotnet run --project M3UProxyApp -- download
dotnet run --project M3UProxyApp -- proxy
```

The modes can also be passed as flags, which is useful in shortcuts and startup scripts:

```powershell
dotnet run --project M3UProxyApp -- --download
dotnet run --project M3UProxyApp -- --proxy
M3UProxyApp.exe --proxy
```

Press `Ctrl+C` to cancel downloads. In proxy mode, press `U` to update the configured M3U and XMLTV files. Press `Q` to exit the application, or use `Ctrl+C` as a fallback.

### Web interface

The sidebar shows the version and build number of the running proxy. The full version appears in the startup log and in the output of `M3UProxyApp --version`. Builds and publishes that compile the app assign the build number automatically. A publish that reuses compiled output keeps that output's build number.

Open `http://127.0.0.1:5050/` in a browser to see Home. Use the configured listen address if it differs. Home shows live proxy responses, active requests, time to response headers, uptime, and local file status. Traffic history covers the last hour and is kept in memory while the app process is running. The left menu opens the Proxy, Playlists, Browser, Service, and Logging settings. **Check connection** sends an Xtream login request to the provider's `player_api.php` endpoint through the configured browser. The log shows the result and duration with `origin=settings`.

**Active streams** shows open proxy stream responses with their playlist, type, client, and elapsed time. The **Client** column shows the direct connection's IP address and the player's reported User-Agent. Missing details appear as `unknown`, and server downloads without a player show a dash.

The app reads channel and video names from the local M3U file, including links on backup addresses or a different port on the same host. For live channels with a matching `tvg-id`, the local XMLTV guide supplies the current programme and its times. The browser loads channel logos from M3U `tvg-logo` URLs and can fall back to XMLTV channel icons. Cached Xtream metadata can supply a movie or series title and the matching season and episode. The local indexes load in the background, and the dashboard makes no additional provider requests for titles. Until a name is available, the activity shows the numeric stream ID when present. For segmented playback, the panel reflects the requests currently transferring.

The panel also shows M3U and EPG transfers from the local cache or upstream, including manual and scheduled downloads. Upstream transfers show the bytes downloaded and a progress bar when the server provides a usable total size. Completed file transfers remain visible briefly so fast cache hits can be seen.

Anyone who can reach the web interface can edit settings without signing in. Edit playlist cards directly or select **Edit** in the other sections. The editor saves to the active configuration file and needs permission to replace it in its directory. Saving rewrites the JSON and removes comments.

Choose **Reload settings** after saving or editing the file externally. The equivalent signal is `POST /_settings/reload`. The proxy validates the saved settings and then reopens its HTTP server inside the same process, including in proxy service mode. Active IPTV streams and in-flight downloads can disconnect. If the new configuration cannot start, the proxy attempts to restore its previous running settings. Open the new listen address if it changed.

In **Playlists**, edit the download folder directly on each card. Choose **Custom URL or path** to override the M3U or EPG endpoint, or **Disabled** to skip EPG downloads. Use **Add playlist** or **Remove**, then save and reload. The reload icon beside each running file downloads only that file and waits for any active download refresh to finish.

Open **Logs** and choose **General** for events such as service startup, scheduled refreshes, and settings changes. Select a playlist to see its download outcomes, cache and upstream responses, connection checks, and errors. Anyone who can reach the web interface can read these logs. The page reads the configured log file and recent archives, with the newest events first. Dates and numbers in the interface follow the browser's regional preferences. **Logging** contains the file logging settings.

Choose **HTTP errors** in Logs or follow the **HTTP 4xx/5xx** link on Home to see failed proxy responses across playlists. The view shows the request, HTTP code and where the error originated. Repeated errors are grouped and counted within the log data read by the page.

Under **Browser → Edit browser**, choose **Test browser** to launch the saved channel or executable and load a local test page. Save any browser changes before testing. The running proxy keeps its current browser until you reload settings.

### Background service mode

On Windows, choose **Register as Windows service** in the console menu to register the current executable in proxy mode. The service uses the selected configuration file and appears as **M3U Proxy** with automatic startup and the virtual account `NT SERVICE\M3UProxy`. Start the service from Windows Services after setting the account permissions described in the service guide.

When running as an installed Windows service, **Service → Service controls → Restart service** performs a full restart from any device that can reach the web interface. The service account needs permission to start and stop its service. Restarting disconnects active streams and interrupts downloads.

Run with `--service --proxy` for continuous proxy operation, or `--service --download` for scheduled downloads without an HTTP server. `--config <path>` selects a configuration file. Service mode uses Windows Service hosting or systemd and displays no menus, keyboard commands, or progress bars.

`Service:RefreshIntervalMinutes` defaults to `60`, and `Service:RefreshOnStartup` defaults to `true`. Set the interval to `0` to disable periodic refresh in proxy service mode. Scheduled and request-triggered downloads cannot overlap. Relative file paths resolve against the selected configuration file's directory, so service working directories do not affect them.

See [Running as a service](docs/services.md) for account permissions, browser prerequisites, logging, installation, and removal on Windows and Linux.

#### Proxy stops after a Windows restart

If the log contains `The requested address is not valid in its context` after a restart, Windows may still be assigning the IP address configured in `proxy.listenUrl`. On initial startup in service mode, M3U Proxy retries an unavailable listen address with increasing delays for about two minutes, then exits if the address is still unavailable.

If the proxy should listen on all IPv4 interfaces, set `proxy.listenUrl` to `http://0.0.0.0:5050` and keep `proxy.publicBaseUrl` set to the address IPTV clients use, such as `http://192.168.1.231:5050`. This lets the listener start before the LAN address is assigned. If you need to listen on a specific interface, **Automatic (Delayed Start)** in Windows Services gives the interface more time to acquire its address.

## Recommended workflow

When `serveDownloadedFiles` is `true`:

1. Run download mode to refresh the configured M3U and XMLTV files.
2. After download mode exits, start proxy mode.
3. Keep the proxy running while the IPTV player refreshes or plays content.
4. Stop the proxy when IPTV access is no longer needed.

In interactive mode, the proxy does not watch files or schedule downloads. An M3U or XMLTV request refreshes only the requested file if it is missing or stale according to `downloadMaxAgeMinutes`. The download can continue if the player disconnects. You can also press `U` while the proxy is running or repeat the download step whenever an immediate refresh is required. Service mode additionally supports scheduled refreshes.

## Configuring a typical IPTV player

The exact labels vary between applications, but most IPTV players accept either an Xtream source or an M3U playlist. Xtream mode is recommended because it gives the player structured live, movie, series, and EPG data.

Add a new Xtream source with:

- **Server:** the configured `publicBaseUrl`, normally `http://127.0.0.1:5050`
- **Username:** the username configured for the playlist, or embedded in its M3U URL
- **Password:** the password configured for the playlist, or embedded in its M3U URL

The proxy rewrites the Xtream login response so the player continues using the local server for subsequent API and stream requests.

Alternatively, add the local M3U URL printed when proxy mode starts. Its format is:

```text
http://127.0.0.1:5050/get.php?username=USER&password=PASSWORD&type=m3u_plus&output=ts
```

The console redacts the password in the displayed URL. Replace the placeholder with the password configured for the playlist.

## EPG behavior

The proxy exposes XMLTV guides at the conventional Xtream endpoint:

```text
http://127.0.0.1:5050/xmltv.php?username=USER&password=PASSWORD
```

An IPTV player using the local Xtream login will normally request this endpoint automatically, so a separate EPG entry should not be necessary.

With `serveDownloadedFiles` enabled, a GET for an M3U or a configured XMLTV guide checks the age of all configured download files. If any file is missing or has reached `downloadMaxAgeMinutes`, the proxy attempts to refresh all downloads before serving the requested file. An XMLTV request for a playlist with no configured guide returns `404` in this mode.

With local serving disabled, a player request for `/get.php` goes to the provider's `/get.php` endpoint. A custom `m3u` path applies to file downloads. An XMLTV request uses the configured guide URL's host and path when available, or the provider's `/xmltv.php` otherwise. Upstream requests use the player's query parameters.

## What uses local files and what uses the provider

With the default `serveDownloadedFiles: true` configuration:

| Request | Source |
| --- | --- |
| M3U playlist | Local downloaded file |
| XMLTV EPG | Local downloaded file |
| Xtream login | Provider through the configured browser |
| Live, movie, and series categories | Provider through the configured browser |
| Movie and series metadata | Provider through the configured browser |
| Live and VOD media | Provider through the configured browser |

The proxy must therefore remain running during catalog refreshes and playback. It can be stopped when the IPTV player is not being used.

## Backup server addresses

Open a playlist under **Playlists** to add, remove, or reorder backup server addresses. Use mirrors that expose the same account and stream IDs. Save and reload settings to apply the order. The **Running server addresses** section shows the preferred address when the page loads. **Check** tests each configured address directly, and **Check all** tests the addresses in order. Results show Xtream login status, response time, and the time of the check.

The proxy keeps the player-facing URL and uses the same account on every configured address. With backups configured, a connection error, an eight-second wait for response headers, or HTTP 408, 500, 502, 503, or 504 can switch a request to the next available address. A failed address is skipped for 30 seconds before becoming eligible again. Access denials, rate limiting, and responses with `Retry-After` are returned directly without trying another address. An interrupted stream can use a backup when the player reconnects.

Failover also applies to downloads and metadata. Absolute M3U or EPG download URLs hosted on a separate origin keep using that host. Playback links from configured origins in playlists, HLS manifests, and metadata are rewritten to the proxy address. Artwork links keep their original hosts.

## Rate limits and polling

Be aware that frequent polling can trigger the provider's rate limits. This is commonly returned as HTTP `429 Too Many Requests`, although some providers use other status codes or temporarily close the connection instead.

Xtream login, category, metadata, and media requests still reach the upstream provider even when `serveDownloadedFiles` is enabled. Multiple players, short automatic refresh intervals, repeated manual refreshes, or monitoring tools can therefore generate more requests than expected.

To reduce the risk:

- Use reasonable playlist, category, and EPG refresh intervals.
- Avoid repeatedly pressing refresh while a previous refresh is still running.
- Avoid running several players or diagnostics tools against the same account simultaneously.
- Prefer the downloaded M3U and XMLTV files for data that does not need to be queried live.
- If the provider returns `429`, stop polling and wait before trying again. Follow the provider's documented limits when available.

Under **Playlists → Movie details**, set a minimum interval for outgoing Xtream `get_vod_info` requests. Start with **1,000 ms** for NXT if browsing movies in IPTV-Zero triggers HTTP 429. Set the interval to **0** to disable this feature. The interval applies only to movie details and leaves playback, other Xtream requests, and playlist downloads unaffected.

The proxy queues up to 16 distinct outstanding movie lookups per playlist with rate limiting enabled. On upstream HTTP 429, the proxy pauses uncached movie lookups for the provider's `Retry-After` duration or the configured fallback of 60 seconds. Home shows outgoing movie details requests in the last minute, upstream 429 responses since startup, queued lookups, and any active pause.

Under **Proxy → Metadata cache**, configure caching for `get_vod_info` and `get_series_info`. Entries retain their original age when restored after a restart. The cache can serve movie details during a rate-limit pause and works independently of rate limiting. The proxy combines simultaneous standard lookups for the same title on the same playlist and evicts the least recently used responses when the shared size limit is reached. An explicit playlist setting `vodInfoCacheMinutes` overrides the global movie cache lifetime for that playlist. Set the override to **0** to skip storing its movie details. Turning off the global cache disables caching for all playlists, including during rate-limit pauses.

## Request logging

Both modes use `Microsoft.Extensions.Logging.ILogger`. Console logging is enabled by default; file logging is opt-in. Configure them independently in `appsettings.json`:

```json
"Logging": {
  "LogLevel": {
    "Default": "Information",
    "Microsoft": "None"
  },
  "Console": {
    "Enabled": true,
    "LogLevel": {
      "Default": "Warning"
    }
  },
  "File": {
    "Enabled": true,
    "Path": "logs/m3uproxy.log",
    "MaxFileSizeBytes": 10485760,
    "RetainedFileCount": 7,
    "LogLevel": {
      "Default": "Information",
      "Microsoft": "None"
    }
  }
}
```

| Level | Request output |
| --- | --- |
| `Trace` or `Debug` | Request starts and all completions. |
| `Information` | Successful completions, warnings, and errors. This is the default. |
| `Warning` | HTTP 4xx and 5xx completions and unhandled failures. |
| `Error` | HTTP 5xx completions and unhandled failures. |
| `Critical` or `None` | No request entries; the application does not emit critical request logs. |

Client cancellations are logged at `Debug` unless the response already has an error status. Unhandled exceptions are logged as failed requests and rethrown. Application and upstream errors include their exception type and sanitized message.

You can override the request category using `Logging:LogLevel:DotNetLab.M3UProxyApp.ProxyRequestLogger`. Provider-specific `Logging:Console:LogLevel` and `Logging:File:LogLevel` settings override shared settings and support category overrides. Without overrides, both providers inherit `Logging:LogLevel` (default `Information`). Keep `Microsoft` at `None` to reduce framework noise. Use **Reload settings** to apply logging changes in proxy mode. `Logging:Console:Enabled` controls diagnostic log entries. Interactive menus, startup information, progress, and fatal error reports remain visible independently.

### File logging settings

| Setting under `Logging:File` | Default | Behavior |
| --- | --- | --- |
| `Enabled` | `false` | Enables file logging in both download and proxy mode. |
| `Path` | `logs/m3uproxy.log` | Active log file. Relative paths resolve against the selected configuration file's directory, independently of the working directory. Parent directories are created automatically. |
| `MaxFileSizeBytes` | `10485760` (10 MiB) | Rotates before the next entry would exceed this size. Minimum is `256`. An oversized entry is replaced by a short warning. |
| `RetainedFileCount` | `7` | Maximum number of files, including the active file. Minimum is `1`. |

Files also rotate on the first write after a UTC date change, including after a restart. Archives are named `<Path>.archive-<UTC timestamp>-<unique ID>`. Retention runs on startup and rotation and only removes archives belonging to that exact configured path. The default bounds new logs to approximately 70 MiB. Changing the path leaves the old location for the operator to clean up. Use a separate path for each application instance.

Each entry contains a UTC timestamp, level, category, and message. Both destinations sanitize formatted messages, categories, and exception messages before writing: HTTP URLs containing paths, credentials, queries, or fragments are replaced entirely, credential-bearing stream paths and query values are masked, and configured provider credentials (including URL-encoded forms), tokens, and authorization values are redacted. Origin URLs without sensitive parts remain visible so the configured proxy addresses can be inspected. Line breaks are escaped to keep entries on one line. Startup, shutdown, download refresh summaries, individual download outcomes, proxy requests, and upstream failures are logged.

At proxy startup, an `Information` entry shows `listen_url` and `public_base_url`. Each configured download is listed with its name, local path, and `status=EXISTS file_age=2h15m` or `status=MISSING file_age=missing`. File ages use the last modification time in UTC. File status is also logged before and after download batches, including scheduled service updates. These entries appear in both enabled logging destinations according to their configured levels.

The file writer uses platform-independent .NET APIs on Windows and Linux. For unattended execution or service mode, configure an absolute path such as `C:\ProgramData\M3UProxy\logs\m3uproxy.log` or `/var/log/m3uproxy/m3uproxy.log`. The service account needs directory traversal, file creation, write, rename, and delete permissions in that directory so rotation and retention can work. Pre-create the directory with those permissions if its parent is not writable. Restrict access to operators who need the logs.

Entries are written and flushed synchronously; graceful shutdown disposes the writer after the final application entry. Ctrl+C and Linux SIGTERM request graceful cancellation. Startup logging failures report to standard error and stop startup. Later write, rotation, or retention failures report to standard error and disable file logging for that run; console logging continues. Monitor standard error in unattended deployments. No entries are queued in memory.

Logs include the request destination, request type, configured source name, client IP address (`client_ip`), player/application identifier (`user_agent`), result status, outcome, and duration. Client details appear on both start and completion entries. Missing details are shown as `unknown`. User-Agent is quoted, escaped, limited to 512 characters, and passed through the same credential redaction as other log fields.

The client IP is the direct connection's remote address; IPv4-mapped IPv6 addresses are shown as IPv4. Forwarded headers are not trusted automatically, so a reverse proxy or shared network gateway can make multiple clients appear under the same IP. User-Agent is supplied by the client and may be absent or identical across players. Raw request URLs, usernames, and passwords remain omitted or redacted.

- `LOCAL` entries are handled by the proxy, such as M3U and XMLTV responses served from downloaded files. Their completion entries include `file_source=CACHE` or `file_source=SERVER_REFRESH` and the resulting `file_age`.
- `UPSTREAM` entries contact the configured provider, such as Xtream API requests and media streams.
- Requests with unknown credentials are `LOCAL` because they are rejected before an upstream connection is attempted.

Example messages with `Debug` enabled (the console also includes the timestamp, level, and category):

```text
--> UPSTREAM GET Xtream get_vod_categories source=Example client_ip=192.168.1.20 user_agent="VLC/3.0.21"
<-- UPSTREAM GET Xtream get_vod_categories source=Example client_ip=192.168.1.20 user_agent="VLC/3.0.21" status=200 outcome=completed duration_ms=842
--> LOCAL GET M3U playlist source=Example client_ip=192.168.1.21 user_agent="IPTV Player"
<-- LOCAL GET M3U playlist source=Example client_ip=192.168.1.21 user_agent="IPTV Player" file_source=CACHE file_age=12m34s status=200 outcome=completed duration_ms=18
<-- LOCAL GET XMLTV EPG source=Example client_ip=192.168.1.21 user_agent="IPTV Player" file_source=SERVER_REFRESH file_age=0s status=200 outcome=completed duration_ms=4321
--> UPSTREAM GET movie stream source=Example client_ip=192.168.1.20 user_agent="VLC/3.0.21"
```

A stream completion entry appears when playback ends or the player closes the connection.

## Local endpoints

The proxy implements the endpoints required by typical Xtream and M3U clients:

| Endpoint | Purpose |
| --- | --- |
| `/get.php` | M3U playlist |
| `/xmltv.php` | XMLTV EPG |
| `/player_api.php` | Xtream login, categories, listings, and metadata |
| `/live/{username}/{password}/...` | Live streams |
| `/movie/{username}/{password}/...` | Movie streams |
| `/series/{username}/{password}/...` | Series episodes |
| `/timeshift/{username}/{password}/...` | Catch-up streams |

Legacy stream paths beginning directly with the username and password are also forwarded.

## Playlists from a movie folder

Open **Playlists → Add playlist**, enter a name and an absolute **Movie folder** path, then save and reload settings. Windows UNC paths such as `\\192.168.1.1\WD5000\Movies` work when the process running M3UProxy can list and read the share. The playlist uses the same Xtream server address and port as the other playlists. Set a unique username and password combination, or leave both blank for `local` / `local`. A previously configured `LocalVod` section appears as a regular playlist and is converted into the `Playlists` list when you save.

The scanner reads movie files and their metadata at startup and hourly. To correct a match, name the video or its containing folder `Title (Year)`, or place a Kodi-style `movie.nfo` and `poster.jpg` beside the video. For a folder with multiple movies, name the NFO after the video, for example `Arrival (2016).nfo`. Existing `movie.xml` files with a `Title` root and local artwork such as `folder.jpg` are supported. An NFO can specify a TMDB ID explicitly:

```xml
<movie>
  <title>Arrival</title>
  <year>2016</year>
  <uniqueid type="tmdb" default="true">329865</uniqueid>
</movie>
```

Set `M3UPROXY_TMDB_TOKEN` in the proxy process environment to enable online matching, fill missing film details and refresh ratings weekly. The Xtream source uses genres from movie metadata as categories. A movie can belong to several genres while appearing once in the full list. Movies without a genre appear under **Uncategorized**. The proxy reads the movie share and streams each video in its original format. The scan log gives the path to the catalog report under `local-vod` beside the app configuration. The report lists movies that still need metadata and folders containing archives or disc images without playable video files.

Use the playlist's entry on **Logs** to see scan, artwork and video requests. Successful scans cache local artwork beside the catalog, so previously cached posters can still be displayed if a share is temporarily unavailable. When using a Windows service, the account on the service's **Log On** tab needs read access to the UNC share for scanning and playback.

## Troubleshooting

### The proxy says that the downloaded playlist or EPG was not found

Run download mode first and check for the files named after the playlist in its configured `folder`. Alternatively, set `serveDownloadedFiles` to `false` to fetch those responses through the configured browser.

### Movie or series categories do not appear

Keep the proxy console open and refresh the playlist in the IPTV player. Look for `get_vod_categories`, `get_series_categories`, and their completion status in the console.

### Playback fails

Check the stream request status in the console:

- `200` or `206` indicates that the provider returned media.
- `401` indicates unknown credentials at the local proxy.
- `4xx` or `5xx` from upstream usually indicates an account, provider, availability, or connection problem.
- Local `502` means the proxy could not complete the upstream browser request.

### Seeking does not work

The proxy forwards the player's `Range` header and the provider's `Content-Range`, `Content-Length`, and `Accept-Ranges` response headers. Seeking still depends on the provider and the media container supporting range access.

### The proxy works locally but not from another device

Verify `listenUrl`, `publicBaseUrl`, the computer's LAN address, and Windows Firewall. Do not use `127.0.0.1` as `publicBaseUrl` when the player is running on a different device.

### The web interface fails to load over HTTPS

Use `http://` with the configured listening address and port for direct browser access. The built-in HTTP listener cannot complete a TLS handshake.

### The configured browser cannot be started

Install the selected Chrome or Edge channel and make sure it can start under the account running the application. Check `browser.channel`, or set `browser.executablePath` to the browser executable. On Linux, install the browser's required system libraries as well. The application uses an installed browser rather than downloading a separate browser build.

## Legal use and responsibility

**M3U Proxy is a neutral software tool, not a content provider.** Its purpose is local HTTP-client compatibility, playlist and EPG handling, and proxying of sources the user is authorized to use. The software does not operate an IPTV service or grant subscriptions, streaming rights, or permission to access any third-party service. The operator supplies source URLs and credentials through configuration; such information must never be published or treated as proof that a source is licensed.

**The person installing or using M3U Proxy is responsible for how it is configured and used.** Before connecting a source, users must ensure that:

- They have lawful access to the source and that the source has the necessary rights to the content.
- Their licenses, subscriptions, and the provider's terms permit the intended access, playback, proxying, and any sharing or retransmission.
- They do not access, copy, restream, share, or distribute protected content without the required permission.
- They do not use this software to defeat DRM, encryption, authentication, paywalls, technical access restrictions, geographic restrictions, rate limits, or other provider-imposed protections without authorization.
- They keep their own credentials secure and comply with applicable copyright, broadcasting, contract, and other laws.

**Using a browser does not create authorization.** The headless Chrome implementation is intended to address HTTP-client compatibility with permitted sources. It is **not** an invitation or authorization to circumvent technical protections, obtain access that a provider has denied, or disregard any service's conditions.

**Independent third-party use.** The developer and contributors do not operate, audit, endorse, or control third-party IPTV services or their content, and cannot control how independent users deploy or configure this software. References to IPTV protocols and endpoints describe technical compatibility, not affiliation with or approval from any IPTV provider.

**Disclaimer and responsibility.** Unlawful or unauthorized use is expressly outside the intended purpose of this project. Users are responsible for the legal consequences of their own actions. **To the extent permitted by applicable law, the developer and contributors disclaim responsibility and liability for misuse by independent third parties**, including copyright infringement, unauthorized streaming, redistribution, or violation of service terms. No disclaimer can make unlawful conduct lawful or exclude liability that applicable law does not allow to be excluded.

This documentation does not constitute legal advice. If the legality of a particular provider, stream, or use case is uncertain, obtain the necessary permissions or professional legal advice **before using the software**.

## Security notes

- Keep the default loopback binding unless LAN access is required.
- Do not expose the proxy directly to the internet.
- Do not commit or share `appsettings.json` with real credentials.
- Treat local M3U files as sensitive because stream URLs commonly contain credentials.
- Console request logging intentionally omits query strings and stream paths that contain credentials.

## Current limitations

- Scheduled refreshes are available in service mode; interactive mode uses manual and request-triggered refreshes.
- Proxy mode must remain running during API access and playback.
- Provider behavior still determines channel availability, codecs, stream quality, and account limits.
- Every proxied upstream request creates an isolated browser context, while the browser process itself is reused.
