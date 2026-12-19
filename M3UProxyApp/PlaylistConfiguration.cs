using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp.LocalVod;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

namespace DotNetLab.M3UProxyApp;

internal static class PlaylistConfiguration
{
    public static IReadOnlyList<Playlist> Load(IConfiguration configuration) =>
        configuration.GetSection("Playlists").GetChildren().Where(section => string.IsNullOrWhiteSpace(section["MovieFolder"])).Select(CreatePlaylist).ToArray();

    public static LocalMoviePlaylist[] LoadLocal(IConfiguration configuration)
    {
        var sections = configuration.GetSection("Playlists").GetChildren().Where(section => string.IsNullOrWhiteSpace(section["MovieFolder"]) is false).ToArray();

        return sections.Length > 0 ? sections.Select(section => CreateLocal(section.Get<PlaylistOptions>()!)).ToArray() : LoadLegacyLocal(configuration);
    }

    public static LocalMoviePlaylist[] LoadLegacyLocal(IConfiguration configuration)
    {
        var legacy = configuration.GetSection("LocalVod");

        if (legacy.GetValue("Enabled", false) is false)
        {
            return [];
        }

        var name = legacy["Name"] ?? "Local VOD";

        return (legacy.GetSection("MovieFolders").Get<string[]>() ?? []).Select((folder, index) => CreateLocal(new PlaylistOptions
        {
            Name = index == 0 ? name : $"{name} {index + 1}", MovieFolder = folder,
            Username = index == 0 ? LocalMoviePlaylist.DefaultCredential : $"local-{index + 1}", UseTmdb = legacy.GetValue("UseTmdb", true)
        })).ToArray();
    }

    private static LocalMoviePlaylist CreateLocal(PlaylistOptions options)
    {
        var folder = options.MovieFolder!.Trim();
        var name = options.Name.Trim();
        var username = string.IsNullOrEmpty(options.Username) ? LocalMoviePlaylist.DefaultCredential : options.Username;
        var password = string.IsNullOrEmpty(options.Password) ? LocalMoviePlaylist.DefaultCredential : options.Password;

        if (name.Length == 0 || name.Any(char.IsControl) || Path.IsPathFullyQualified(folder) is false)
        {
            throw new InvalidOperationException("Each local movie playlist requires a name and an absolute movie folder.");
        }

        if (IsPathCredential(username) is false || IsPathCredential(password) is false)
        {
            throw new InvalidOperationException($"Local movie playlist '{name}' credentials must be valid playback path segments.");
        }

        return new LocalMoviePlaylist(name, Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), username, password, options.UseTmdb);
    }

    private static bool IsPathCredential(string credential) => credential is not ("." or "..") && credential.Any(character => char.IsControl(character) || character is '/' or '\\') is false;

    public static void ValidateSources(IReadOnlyList<ProxySource> external, LocalMoviePlaylist[] local)
    {
        var credentials = external.Select(source => (source.Username, source.Password)).Concat(local.Select(source => (source.Username, source.Password)));

        if (credentials.Distinct().Count() != external.Count + local.Length)
        {
            throw new InvalidOperationException("Each playlist must use a unique username and password combination.");
        }

        if (local.Select(playlist => playlist.MovieFolder).Distinct(VodFiles.Paths).Count() != local.Length)
        {
            throw new InvalidOperationException("Each local movie playlist must use a different movie folder.");
        }
    }

    public static IReadOnlyCollection<DownloadJob> GetDownloads(IEnumerable<Playlist> playlists) =>
        playlists.SelectMany(playlist => playlist.Epg is { } epg ? new[] { playlist.M3u, epg } : [playlist.M3u]).ToArray();

    private static Playlist CreatePlaylist(IConfigurationSection section)
    {
        var options = new PlaylistOptions { Epg = string.IsNullOrWhiteSpace(section["ServerUrl"]) ? null : "xmltv.php" };
        section.Bind(options);
        var name = options.Name?.Trim();

        if (name is null or "" or "." or ".." || name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) >= 0 || name.Any(char.IsControl) || IsReservedFileName(name))
        {
            throw new InvalidOperationException("Each playlist name must be a valid file name.");
        }

        var server = string.IsNullOrWhiteSpace(options.ServerUrl) ? null : ProxySourceFactory.ValidateBaseUri(options.ServerUrl, $"Playlist '{name}' serverUrl");
        var hasCredentials = options.Username is not null || options.Password is not null;

        if (hasCredentials && (string.IsNullOrEmpty(options.Username) || string.IsNullOrEmpty(options.Password)))
        {
            throw new InvalidOperationException($"Playlist '{name}' must specify both username and password.");
        }

        var folder = ResolveFolder(options.Folder, AppContext.BaseDirectory);
        var m3uEndpoint = options.M3u ?? (server is not null ? "get.php?type=m3u_plus&output=ts" : string.Empty);
        var m3u = CreateDownload(name, m3uEndpoint, server, options, folder, ".m3u", "M3U");
        var epg = string.IsNullOrWhiteSpace(options.Epg) ? null : CreateDownload(name, options.Epg, server, options, folder, ".xmltv", "EPG");

        if (options.BackupServerUrls is { Length: > 0 } backupUrls)
        {
            var primary = server is null ? new Uri(new Uri(m3u.Url).GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)) : ValidateServerOrigin(server.AbsoluteUri, $"Playlist '{name}' serverUrl");
            var backups = backupUrls.Select(value => ValidateServerOrigin(value, $"Playlist '{name}' backupServerUrls")).ToArray();

            if (backups.Contains(primary) || backups.Distinct().Count() < backups.Length)
            {
                throw new InvalidOperationException($"Playlist '{name}' must use a different URL for each server.");
            }

            var servers = new UpstreamServerPool(primary, backups);
            m3u = m3u with { Servers = servers };
            epg = epg is null ? null : epg with { Servers = servers };
        }

        ValidateRange(options.VodInfoIntervalMilliseconds, 0, 60_000, name, nameof(options.VodInfoIntervalMilliseconds));

        if (options.VodInfoCacheMinutes is < 0)
        {
            throw new InvalidOperationException($"Playlist '{name}' {nameof(options.VodInfoCacheMinutes)} must be at least 0.");
        }

        ValidateRange(options.VodInfoCooldownSeconds, 1, 3_600, name, nameof(options.VodInfoCooldownSeconds));
        var vodInfo = new VodInfoOptions(options.VodInfoIntervalMilliseconds, options.VodInfoCacheMinutes, options.VodInfoCooldownSeconds);
        var logoUrl = ReadLogoUrl(options.LogoUrl, name, m3u);
        var logoFile = options.LogoFile?.Trim();

        if (logoFile is { Length: > 0 } && (LogoAddress.IsValidFileName(logoFile) is false || logoUrl is not null))
        {
            throw new InvalidOperationException($"Playlist '{name}' must specify either a valid uploaded logo file or a logo URL.");
        }

        return new Playlist(name, m3u, epg) { VodInfo = vodInfo, LogoUrl = logoUrl, LogoFile = logoFile is { Length: > 0 } ? logoFile : null };
    }

    private static string? ReadLogoUrl(string? address, string playlistName, DownloadJob m3u)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var credentials = QueryHelpers.ParseQuery(new Uri(m3u.Url).Query);

        return LogoAddress.ReadUrl(address, credentials["username"].FirstOrDefault(), credentials["password"].FirstOrDefault())
            ?? throw new InvalidOperationException($"Playlist '{playlistName}' logoUrl must be an absolute HTTP or HTTPS image URL without account credentials.");
    }

    private static Uri ValidateServerOrigin(string value, string setting)
    {
        var origin = ProxySourceFactory.ValidateBaseUri(value, setting);

        if (origin.UserInfo.Length > 0 || origin.Query.Length > 0 || origin.Fragment.Length > 0)
        {
            throw new InvalidOperationException($"{setting} cannot include credentials, a query, or a fragment.");
        }

        return origin;
    }

    private static void ValidateRange(int value, int minimum, int maximum, string playlist, string property)
    {
        if (value < minimum || value > maximum)
        {
            throw new InvalidOperationException($"Playlist '{playlist}' {property} must be between {minimum} and {maximum}.");
        }
    }

    public static string ResolveFolder(string? folder, string basePath) => Path.GetFullPath(string.IsNullOrWhiteSpace(folder) ? PlaylistOptions.DefaultFolder : folder, basePath);

    private static bool IsReservedFileName(string name) => Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])\s*(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static DownloadJob CreateDownload(string name, string endpoint, Uri? server, PlaylistOptions options, string folder, string extension, string kind)
    {
        if (TryResolveEndpoint(endpoint, server, out var uri) is false)
        {
            throw new InvalidOperationException($"The {kind} endpoint for playlist '{name}' must be an HTTP URL or a path relative to serverUrl.");
        }

        var url = options.Username is null ? uri.AbsoluteUri : AddCredentials(uri, options.Username, options.Password!);

        return new DownloadJob { Name = $"{name} {kind}", Url = url, FilePath = Path.Combine(folder, name + extension) };
    }

    private static bool TryResolveEndpoint(string endpoint, Uri? server, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        return (server is not null ? Uri.TryCreate(server, endpoint, out uri) : Uri.TryCreate(endpoint, UriKind.Absolute, out uri)) && uri.Scheme is "http" or "https";
    }

    private static string AddCredentials(Uri endpoint, string username, string password)
    {
        var query = QueryHelpers.ParseQuery(endpoint.Query);
        query["username"] = username;
        query["password"] = password;

        return new UriBuilder(endpoint) { Query = QueryString.Create(query).Value }.Uri.AbsoluteUri;
    }
}
