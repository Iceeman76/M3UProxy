using System.Globalization;
using System.Net;
using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp.LocalVod;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp.Web;

internal static class SettingsPage
{
    public const string PlaylistsPlaceholder = "<!--running-playlists-->";
    public const string LogsPlaceholder = "<!--log-view-->";
    public const string MetadataCachePlaceholder = "<!--metadata-cache-controls-->";

    private const string MetadataCacheStatus = """
        <div data-metadata-cache-status>
            <dl>
                <div class="setting">
                    <dt><label for="metadata-cache-usage">Cache usage</label></dt>
                    <dd>
                        <span id="metadata-cache-usage-text" data-cache-usage>–</span>
                        <meter id="metadata-cache-usage" aria-describedby="metadata-cache-usage-text" hidden></meter>
                    </dd>
                </div>
                <div class="setting"><dt>Cached movies / series</dt><dd data-cache-entries>–</dd></div>
                <div class="setting"><dt>Oldest entry</dt><dd data-cache-oldest>–</dd></div>
                <div class="setting"><dt>Newest entry</dt><dd data-cache-newest>–</dd></div>
            </dl>
        </div>
        """;

    public const string MetadataCacheControls = """
        <div class="connection-actions metadata-cache-actions">
            <button type="button" data-clear-metadata-cache>Clear cache</button>
            <span class="check-result" role="status"></span>
        </div>
        <details class="metadata-cache-entries" data-metadata-cache-entries>
            <summary>Cached titles</summary>
            <div class="metadata-cache-table" hidden>
                <table aria-label="Cached titles, most recently used first">
                    <thead>
                        <tr><th scope="col">Title</th><th scope="col">Type</th><th scope="col">Playlist</th><th scope="col">Age</th></tr>
                    </thead>
                    <tbody></tbody>
                </table>
            </div>
            <p class="note" role="status" data-cache-list-status></p>
            <div class="connection-actions">
                <button type="button" data-cache-previous hidden>Previous</button>
                <button type="button" data-cache-next hidden>Next</button>
                <button type="button" data-cache-refresh>Refresh</button>
            </div>
        </details>
        """;

    public static string RenderServiceControls(DateTimeOffset startedAt, bool showRestart)
    {
        var timestamp = startedAt.ToString("O", CultureInfo.InvariantCulture);
        var localTime = startedAt.ToString("yyyy-MM-dd HH:mm:ss 'UTC'zzz", CultureInfo.InvariantCulture);
        var title = showRestart ? "Service controls" : "Service status";
        var restart = showRestart ? """
                <p class="note">A restart disconnects active streams and interrupts downloads.</p>
                <div class="connection-actions">
                    <button type="button" data-restart-service>Restart service</button>
                    <span class="check-result" data-service-restart-status role="status"></span>
                </div>
            """ : "";

        return $$"""
            <section class="panel" aria-labelledby="service-controls-title">
                <h2 id="service-controls-title">{{title}}</h2>
                <div class="playlist-body service-controls-body">
                    <p><strong>Service started</strong> <time datetime="{{timestamp}}">{{localTime}}</time></p>
                    {{restart}}
                </div>
            </section>
            """;
    }

    public static IReadOnlyDictionary<string, string> Create(IConfiguration configuration, bool service, string template, string dashboard, bool editable, bool reloadable)
    {
        var proxy = configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
        var browser = configuration.GetSection("Browser").Get<BrowserOptions>() ?? new BrowserOptions();
        var schedule = configuration.GetSection("Service").Get<ServiceOptions>() ?? new ServiceOptions();
        var connection = new Group("Connection", [new("Listen URL", DisplayOrigin(proxy.ListenUrl), "Address the web interface and proxy listen on."), new("Public base URL", DisplayOrigin(proxy.PublicBaseUrl), "Address included in links sent to IPTV clients.")]);
        var cache = new Group("Downloaded files", [new("Serve downloaded files", Enabled(proxy.ServeDownloadedFiles)), NumberField("Maximum file age", proxy.DownloadMaxAgeMinutes, " min")]);
        var metadata = proxy.MetadataCache;
        var metadataCache = new Group("Metadata cache", [new("Cache enabled", Enabled(metadata.Enabled), "Store movie and series details in memory and on disk."), new("Cache folder", DisplayValue(metadata.Folder, MetadataCacheOptions.DefaultFolder)), NumberField("Maximum cache size", metadata.MaxSizeMiB, " MiB"), NumberField("Cache lifetime", metadata.MaxAgeMinutes, " min")], MetadataCacheStatus + MetadataCachePlaceholder);
        var browserSelection = new Group("Browser selection", [new("Channel", browser.Channel), new("Executable path", DisplayValue(browser.ExecutablePath, "Automatic"), "An explicit path overrides the channel.")]);
        var refreshInterval = schedule.RefreshIntervalMinutes is 0 ? new Field("Refresh interval", "Disabled") : NumberField("Refresh interval", schedule.RefreshIntervalMinutes, " min");
        var downloadSchedule = new Group("Download schedule", [new("Service mode", Enabled(service)), new("Refresh on startup", Enabled(schedule.RefreshOnStartup)), refreshInterval]);
        var sections = new Section[]
        {
            new("home", "Home", "Live traffic and local file status.", [], dashboard),
            new("proxy", "Proxy", "Network addresses, downloaded files and metadata caching.", [connection, cache, metadataCache]),
            new("playlists", "Playlists", "Provider connections and the local files used by the proxy.", [], PlaylistsPlaceholder),
            new("browser", "Browser", "Browser used for downloads and upstream proxy requests.", [browserSelection]),
            new("service", "Service", "Schedule used when the proxy runs as a background service.", [downloadSchedule]),
            new("logs", "Logs", "Recent events from the log file.", [], LogsPlaceholder),
            CreateLoggingSection(configuration.GetSection("Logging"))
        };

        return sections.ToDictionary(section => section.Id, section => RenderPage(section, sections, template, editable, reloadable), StringComparer.OrdinalIgnoreCase);
    }

    public static string RenderPlaylists(IReadOnlyList<ProxySource> sources, bool editable, PlaylistConnectionCheck connectionCheck, LocalMoviePlaylist[]? localPlaylists = null, Uri? publicBaseUri = null)
    {
        var cards = string.Concat(sources.Select((source, index) => RenderPlaylist(source, index, editable, connectionCheck)));
        cards += string.Concat((localPlaylists ?? []).Select((playlist, index) => RenderLocalPlaylist(playlist, sources.Count + index, publicBaseUri!)));

        return editable ? $"<div class=\"running-playlists\" data-running-playlists>{cards}</div>" : cards;
    }

    private static string RenderLocalPlaylist(LocalMoviePlaylist playlist, int index, Uri publicBaseUri)
    {
        var title = WebUtility.HtmlEncode(playlist.Name);
        var connection = WebUtility.HtmlEncode(publicBaseUri.GetLeftPart(UriPartial.Authority));
        var folder = WebUtility.HtmlEncode(playlist.MovieFolder);
        var username = WebUtility.HtmlEncode(playlist.Username);

        return $$"""
            <details class="panel playlist" data-running-source="{{index}}">
                <summary class="playlist-header"><h2>{{title}}</h2></summary>
                <div class="playlist-body" data-local-connection>
                    <dl class="connection-fields">
                        <div><dt>Movie folder</dt><dd>{{folder}}</dd></div>
                        <div><dt>Xtream server</dt><dd>{{connection}}</dd></div>
                        <div><dt>Username</dt><dd>{{username}}</dd></div>
                    </dl>
                </div>
            </details>
            """;
    }

    private static string RenderPlaylist(ProxySource source, int index, bool editable, PlaylistConnectionCheck connectionCheck)
    {
        var title = WebUtility.HtmlEncode(source.Name);
        var logoUrl = WebUtility.HtmlEncode(source.LogoFile is { } file ? PlaylistLogoFiles.Address(file) : source.LogoUrl);
        var username = WebUtility.HtmlEncode(source.Username);
        var folder = WebUtility.HtmlEncode(Path.GetDirectoryName(source.Playlist.FilePath));
        var m3u = RenderDownloadFile(source.Playlist, index, "m3u", "M3U", editable);
        var epg = RenderDownloadFile(source.Epg, index, "xmltv", "XMLTV", editable);
        var movieDetails = source.VodInfo.IntervalMilliseconds is 0
            ? "Rate limiting disabled"
            : $"{source.VodInfo.IntervalMilliseconds} ms interval · {source.VodInfo.CooldownSeconds} s fallback pause";
        var servers = RenderServerChecks(source, index, connectionCheck);

        return $$"""
            <details class="panel playlist" data-running-source="{{index}}">
                <summary class="playlist-header"><h2><span class="playlist-logo" data-playlist-logo="{{logoUrl}}" aria-hidden="true"></span>{{title}}</h2></summary>
                <div class="playlist-body">
                    <h3>Connection</h3>
                    <dl class="connection-fields">
                        <div><dt>Username</dt><dd>{{username}}</dd></div>
                        <div><dt>Password</dt><dd><span aria-hidden="true">••••••••</span><span class="visually-hidden">Configured</span></dd></div>
                        <div class="server-field"><dt>Movie details</dt><dd>{{movieDetails}}</dd></div>
                    </dl>
                    {{servers}}
                </div>
                <dl class="stored-files">
                    <div class="running-folder"><dt>Folder</dt><dd>{{folder}}</dd></div>
                    {{m3u}}
                    {{epg}}
                </dl>
            </details>
            """;
    }

    private static string RenderServerChecks(ProxySource source, int playlistIndex, PlaylistConnectionCheck connectionCheck)
    {
        var origins = source.ServerUrls;
        var preferred = source.Servers is { } pool ? pool.PreferredIndex : 0;
        var rows = string.Concat(origins.Select((origin, index) =>
        {
            var address = WebUtility.HtmlEncode(origin.GetLeftPart(UriPartial.Authority));
            var label = index is 0 ? "Primary" : $"Backup {index}";
            var active = origins.Count > 1 && preferred == index ? " · Preferred" : "";
            var check = connectionCheck.GetStatus(source, index);
            var state = check is null ? "" : check.Online ? "success" : "error";
            var result = check is null ? "Not checked" : WebUtility.HtmlEncode($"{(check.Online ? "Online" : check.Message)} · {check.ElapsedMilliseconds} ms · {check.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}");

            return $$"""
                <li class="upstream-server">
                    <div><small>{{label}}{{active}}</small> <strong>{{address}}</strong></div>
                    <div class="connection-actions">
                        <button type="button" data-server-check="{{playlistIndex}}/servers/{{index}}" aria-label="Check {{address}}">Check</button>
                        <span class="check-result" data-state="{{state}}" role="status">{{result}}</span>
                    </div>
                </li>
                """;
        }));
        var checkAll = origins.Count > 1 ? """<div class="connection-actions"><button type="button" data-check-all-servers>Check all</button></div>""" : "";
        var unavailable = preferred is null ? """<p class="note">All server addresses are temporarily unavailable.</p>""" : "";

        return $$"""
            <section class="upstream-servers" data-server-checks>
                <h3>Running server addresses</h3>
                {{unavailable}}
                <ul>{{rows}}</ul>
                {{checkAll}}
            </section>
            """;
    }

    public static string RenderLogs(IReadOnlyList<string> playlists)
    {
        var options = string.Concat(playlists.Select((name, index) => $"<option value=\"{index}\">{WebUtility.HtmlEncode(name)}</option>"));
        var levels = string.Concat(Enum.GetValues<LogLevel>().Where(level => level is not LogLevel.None).Select(level => $"<option{(level is LogLevel.Information ? " selected" : "")}>{level}</option>"));

        return $$"""
            <section class="panel log-view" data-log-view aria-label="Recent log">
                <div class="log-controls">
                    <label>Log source <select data-log-source><option value="">General</option><option value="errors">HTTP errors</option>{{options}}</select></label>
                    <label>Log level <select data-log-level><option value="">All levels</option>{{levels}}</select></label>
                    <button type="button" data-refresh-log>Refresh log</button>
                </div>
                <p class="note" data-log-status role="status"></p>
                <ul data-log-entries></ul>
            </section>
            """;
    }

    private static string RenderDownloadFile(DownloadJob? job, int index, string kind, string label, bool editable)
    {
        var file = job is null ? "Not configured" : WebUtility.HtmlEncode(Path.GetFileName(job.FilePath));
        var action = editable && job is not null
            ? $"""
               <button type="button" class="reload-file" data-update-file="{index}/update/{kind}" aria-label="Update {label}" title="Update {label}">
                   <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                       <path d="M4 10a8 8 0 0 1 13.7-3.7L20 9m0-5v5h-5M20 14a8 8 0 0 1-13.7 3.7L4 15m0 5v-5h5"/>
                   </svg>
               </button>
               <div class="file-transfer" data-file-transfer hidden>
                   <progress aria-label="{label} download progress"></progress>
                   <span data-transfer-amount></span>
               </div>
               <span class="check-result" role="status"></span>
               """
            : "";
        var bytes = GetLocalFileSize(job);
        var size = bytes is { } length ? WebUtility.HtmlEncode(DownloadMode.FormatBytes(length)) : "";
        var sizeAttribute = bytes is { } sizeBytes ? $" data-size-bytes=\"{sizeBytes.ToString(CultureInfo.InvariantCulture)}\"" : "";

        return $"""
            <div><dt>{label}</dt><dd class="file-actions"><span>{file} <span class="file-size" data-file-size{sizeAttribute}>{size}</span></span>{action}</dd></div>
            """;
    }

    public static long? GetLocalFileSize(DownloadJob? job)
    {
        var file = job is null ? null : new FileInfo(job.FilePath);

        return file is { Exists: true } ? file.Length : null;
    }

    private static Section CreateLoggingSection(IConfigurationSection logging)
    {
        var fileLog = logging.GetSection("File").Get<FileLogOptions>() ?? new FileLogOptions();
        var consoleEnabled = logging.GetValue("Console:Enabled", true);
        var console = new Group("Console", [new("Console logging", Enabled(consoleEnabled)), .. LogLevels(logging.GetSection("Console:LogLevel"))]);
        var file = new Group("Log file", [new("File logging", Enabled(fileLog.Enabled)), new("Log file path", fileLog.Path), NumberField("Maximum file size", fileLog.MaxFileSizeBytes, " bytes"), NumberField("Retained files", fileLog.RetainedFileCount), .. LogLevels(logging.GetSection("File:LogLevel"))]);
        var shared = new Group("Shared log levels", [.. LogLevels(logging.GetSection("LogLevel"), includeDefault: true)]);

        return new Section("logging", "Logging", "Log destinations, file rotation and category levels.", [console, file, shared]);
    }

    private static string RenderPage(Section selected, IEnumerable<Section> sections, string template, bool editable, bool reloadable)
    {
        var home = selected.Id is "home";
        var navigation = string.Concat(sections.Select(section => $"<a href=\"{(section.Id is "home" ? "/" : $"/?section={section.Id}")}\"{(section == selected ? " aria-current=\"page\"" : "")}>{section.Title}</a>"));
        var groups = selected.Content ?? string.Concat(selected.Groups.Select(RenderGroup));
        var editor = selected.Id switch
        {
            _ when editable is false => "",
            "home" or "logs" => "",
            "playlists" => RenderPlaylistEditor(reloadable),
            _ => RenderEditor(selected.Id, reloadable)
        };

        return template.Replace("{{navigation}}", navigation, StringComparison.Ordinal)
            .Replace("{{app-version}}", WebUtility.HtmlEncode(AppVersion.Display), StringComparison.Ordinal)
            .Replace("{{app-version-full}}", WebUtility.HtmlEncode(AppVersion.Full), StringComparison.Ordinal)
            .Replace("{{page-title}}", home ? "Home · M3U Proxy" : $"{selected.Title} · Settings · M3U Proxy", StringComparison.Ordinal)
            .Replace("{{section-title}}", home ? "Proxy overview" : selected.Title, StringComparison.Ordinal)
            .Replace("{{section-description}}", selected.Description, StringComparison.Ordinal)
            .Replace("{{editor}}", editor, StringComparison.Ordinal)
            .Replace("{{view-note}}", selected.Id is "home" or "logs" ? "" : "<p class=\"note\">These values reflect the running proxy.</p>", StringComparison.Ordinal)
            .Replace("{{groups}}", groups, StringComparison.Ordinal);
    }

    private static string RenderPlaylistEditor(bool reloadable) => $$"""
        <form class="editor playlist-editor" data-settings-editor="playlists">
            <div class="playlist-toolbar" data-edit hidden>
                <button type="button" data-add-playlist>Add playlist</button>
                <button type="submit">Save settings</button>
                {{(reloadable ? "<button type=\"button\" data-reload>Reload settings</button>" : "")}}
            </div>
            <p class="check-result" data-editor-status role="status"></p>
            <div class="editor-fields" data-fields></div>
        </form>
        <script src="/_settings/editor.js" defer></script>
        """;

    private static string RenderEditor(string section, bool reloadable) => $$"""
        <details class="panel editor" data-settings-editor="{{section}}">
            <summary>Edit {{section}}</summary>
            <form class="editor-body">
                <div data-edit hidden>
                    <div class="editor-fields" data-fields></div>
                    <div class="editor-actions">
                        <button type="submit">Save settings</button>
                        {{(reloadable ? "<button type=\"button\" data-reload>Reload settings</button>" : "")}}
                    </div>
                </div>
                <p class="check-result" data-editor-status role="status"></p>
            </form>
        </details>
        <script src="/_settings/editor.js" defer></script>
        """;

    private static string RenderGroup(Group group)
    {
        var title = WebUtility.HtmlEncode(group.Title);
        var fields = string.Concat(group.Fields.Select(RenderField));

        return $"<section class=\"panel\"><h2>{title}</h2><dl>{fields}</dl>{group.Controls}</section>";
    }

    private static string RenderField(Field field)
    {
        var label = WebUtility.HtmlEncode(field.Label);
        var value = WebUtility.HtmlEncode(field.Value);
        var description = field.Description is null ? "" : $"<span>{WebUtility.HtmlEncode(field.Description)}</span>";

        if (field.Numeric)
        {
            value = $"<span data-display-number=\"{value}\">{value}</span>{WebUtility.HtmlEncode(field.Unit)}";
        }

        return $"<div class=\"setting\"><dt>{label}{description}</dt><dd>{value}</dd></div>";
    }

    private static IEnumerable<Field> LogLevels(IConfigurationSection section, bool includeDefault = false)
    {
        var levels = section.GetChildren().Select(level => new Field(level.Key, Enum.TryParse<LogLevel>(level.Value, true, out var value) && Enum.IsDefined(value) ? value.ToString() : "Invalid level"));

        return includeDefault && section["Default"] is null ? levels.Prepend(new Field("Default", "Information")) : levels;
    }

    private static string DisplayOrigin(string url) => new Uri(url).GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);

    private static string DisplayValue(string? value, string fallback = "Not configured") => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string Enabled(bool enabled) => enabled ? "Enabled" : "Disabled";

    private static Field NumberField(string label, IFormattable number, string unit = "") => new(label, number.ToString(null, CultureInfo.InvariantCulture)) { Numeric = true, Unit = unit };

    private sealed record Section(string Id, string Title, string Description, IReadOnlyList<Group> Groups, string? Content = null);

    private sealed record Group(string Title, IReadOnlyList<Field> Fields, string Controls = "");

    private sealed record Field(string Label, string Value, string? Description = null)
    {
        public bool Numeric { get; init; }
        public string Unit { get; init; } = "";
    }
}
