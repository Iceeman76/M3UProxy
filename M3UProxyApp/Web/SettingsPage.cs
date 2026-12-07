using System.Globalization;
using System.Net;
using DotNetLab.M3UProxy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp.Web;

internal static class SettingsPage
{
    public static IReadOnlyDictionary<string, string> Create(IConfiguration configuration, IReadOnlyList<ProxySource> sources, bool service, string template)
    {
        var proxy = configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
        var browser = configuration.GetSection("Browser").Get<BrowserOptions>() ?? new BrowserOptions();
        var schedule = configuration.GetSection("Service").Get<ServiceOptions>() ?? new ServiceOptions();
        var connection = new Group("Connection", [new("Listen URL", DisplayOrigin(proxy.ListenUrl), "Address the web interface and proxy listen on."), new("Public base URL", DisplayOrigin(proxy.PublicBaseUrl), "Address included in links sent to IPTV clients.")]);
        var cache = new Group("Downloaded files", [new("Serve downloaded files", Enabled(proxy.ServeDownloadedFiles)), new("Maximum file age", Minutes(proxy.DownloadMaxAgeMinutes))]);
        var browserSelection = new Group("Browser selection", [new("Channel", browser.Channel), new("Executable path", DisplayValue(browser.ExecutablePath, "Automatic"), "An explicit path overrides the channel.")]);
        var refreshInterval = schedule.RefreshIntervalMinutes is 0 ? "Disabled" : Minutes(schedule.RefreshIntervalMinutes);
        var downloadSchedule = new Group("Download schedule", [new("Service mode", Enabled(service)), new("Refresh on startup", Enabled(schedule.RefreshOnStartup)), new("Refresh interval", refreshInterval)]);
        var sections = new Section[]
        {
            new("proxy", "Proxy", "Network addresses and playlist caching.", [connection, cache]),
            new("playlists", "Playlists", "Provider connections and the local files used by the proxy.", [], string.Concat(sources.Select(RenderPlaylist))),
            new("browser", "Browser", "Browser used for downloads and upstream proxy requests.", [browserSelection]),
            new("service", "Service", "Schedule used when the proxy runs as a background service.", [downloadSchedule]),
            CreateLoggingSection(configuration.GetSection("Logging"))
        };

        return sections.ToDictionary(section => section.Id, section => RenderPage(section, sections, template), StringComparer.OrdinalIgnoreCase);
    }

    private static string RenderPlaylist(ProxySource source, int index)
    {
        var title = WebUtility.HtmlEncode(source.Name);
        var server = WebUtility.HtmlEncode(source.UpstreamBaseUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));
        var username = WebUtility.HtmlEncode(source.Username);
        var folder = WebUtility.HtmlEncode(Path.GetDirectoryName(source.Playlist.FilePath));
        var m3u = WebUtility.HtmlEncode(Path.GetFileName(source.Playlist.FilePath));
        var epg = WebUtility.HtmlEncode(source.Epg is { } guide ? Path.GetFileName(guide.FilePath) : "Not configured");

        return $$"""
            <section class="panel playlist" aria-labelledby="playlist-{{index}}">
                <header class="playlist-header">
                    <h3 id="playlist-{{index}}">{{title}}</h3>
                </header>
                <div class="playlist-body">
                    <h4>Connection</h4>
                    <dl class="connection-fields">
                        <div class="server-field"><dt>Server URL</dt><dd>{{server}}</dd></div>
                        <div><dt>Username</dt><dd>{{username}}</dd></div>
                        <div><dt>Password</dt><dd><span aria-hidden="true">••••••••</span><span class="visually-hidden">Configured</span></dd></div>
                    </dl>
                    <div class="connection-actions">
                        <button type="button" data-connection-check="{{index}}" aria-describedby="check-result-{{index}}">Check connection</button>
                        <span id="check-result-{{index}}" class="check-result" role="status"></span>
                    </div>
                </div>
                <details>
                    <summary>Local files</summary>
                    <dl class="stored-files">
                        <div><dt>Folder</dt><dd>{{folder}}</dd></div>
                        <div><dt>M3U</dt><dd>{{m3u}}</dd></div>
                        <div><dt>XMLTV</dt><dd>{{epg}}</dd></div>
                    </dl>
                </details>
            </section>
            """;
    }

    private static Section CreateLoggingSection(IConfigurationSection logging)
    {
        var fileLog = logging.GetSection("File").Get<FileLogOptions>() ?? new FileLogOptions();
        var consoleEnabled = logging.GetValue("Console:Enabled", true);
        var size = $"{fileLog.MaxFileSizeBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes";
        var retainedFiles = fileLog.RetainedFileCount.ToString(CultureInfo.InvariantCulture);
        var console = new Group("Console", [new("Console logging", Enabled(consoleEnabled)), .. LogLevels(logging.GetSection("Console:LogLevel"))]);
        var file = new Group("Log file", [new("File logging", Enabled(fileLog.Enabled)), new("Log file path", fileLog.Path), new("Maximum file size", size), new("Retained files", retainedFiles), .. LogLevels(logging.GetSection("File:LogLevel"))]);
        var shared = new Group("Shared log levels", [.. LogLevels(logging.GetSection("LogLevel"), includeDefault: true)]);

        return new Section("logging", "Logging", "Log destinations, file rotation and category levels.", [console, file, shared]);
    }

    private static string RenderPage(Section selected, IEnumerable<Section> sections, string template)
    {
        var navigation = string.Concat(sections.Select(section => $"<a href=\"/?section={section.Id}\"{(section == selected ? " aria-current=\"page\"" : "")}>{section.Title}</a>"));
        var groups = selected.Content ?? string.Concat(selected.Groups.Select(RenderGroup));

        return template.Replace("{{navigation}}", navigation, StringComparison.Ordinal)
            .Replace("{{section-title}}", selected.Title, StringComparison.Ordinal)
            .Replace("{{section-description}}", selected.Description, StringComparison.Ordinal)
            .Replace("{{groups}}", groups, StringComparison.Ordinal);
    }

    private static string RenderGroup(Group group)
    {
        var title = WebUtility.HtmlEncode(group.Title);
        var fields = string.Concat(group.Fields.Select(RenderField));

        return $"<section class=\"panel\"><h3>{title}</h3><dl>{fields}</dl></section>";
    }

    private static string RenderField(Field field)
    {
        var label = WebUtility.HtmlEncode(field.Label);
        var value = WebUtility.HtmlEncode(field.Value);
        var description = field.Description is null ? "" : $"<span>{WebUtility.HtmlEncode(field.Description)}</span>";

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

    private static string Minutes(double minutes) => $"{minutes.ToString(CultureInfo.InvariantCulture)} min";

    private sealed record Section(string Id, string Title, string Description, IReadOnlyList<Group> Groups, string? Content = null);

    private sealed record Group(string Title, IReadOnlyList<Field> Fields);

    private sealed record Field(string Label, string Value, string? Description = null);
}
