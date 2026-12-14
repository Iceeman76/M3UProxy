using Microsoft.AspNetCore.WebUtilities;

namespace DotNetLab.M3UProxyApp;

public static class ProxySourceFactory
{
    public static IReadOnlyList<ProxySource> Create(IReadOnlyCollection<Playlist> playlists)
    {
        if (playlists.Count is 0)
        {
            throw new InvalidOperationException("No playlists are configured.");
        }

        var sources = playlists.Select(CreateSource).ToArray();
        var duplicateCredentials = sources.GroupBy(source => (source.Username, source.Password)).FirstOrDefault(group => group.Count() > 1);

        if (duplicateCredentials is not null)
        {
            throw new InvalidOperationException("Proxy sources must use unique upstream username and password combinations.");
        }

        return sources;
    }

    public static Uri ValidateBaseUri(string value, string settingName)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) is false || uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException($"{settingName} must be an absolute HTTP URL.");
        }

        if (uri.AbsolutePath is not "/")
        {
            throw new InvalidOperationException($"{settingName} cannot contain a path.");
        }

        return uri;
    }

    internal static void ValidateBackupServers(IReadOnlyList<ProxySource> sources, Uri publicBaseUri, Uri listenUri)
    {
        foreach (var source in sources)
        {
            if (source.Servers is { } servers && servers.Origins.Skip(1).Any(backup => SameOrigin(backup, publicBaseUri) || SameOrigin(backup, listenUri)))
            {
                throw new InvalidOperationException($"Playlist '{source.Name}' backup server URLs cannot point to this proxy.");
            }
        }
    }

    private static bool SameOrigin(Uri left, Uri right) => Uri.Compare(left, right, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) is 0;

    private static ProxySource CreateSource(Playlist playlist)
    {
        var playlistUri = new Uri(playlist.M3u.Url, UriKind.Absolute);
        var credentials = QueryHelpers.ParseQuery(playlistUri.Query);

        if (credentials.TryGetValue("username", out var username) is false || credentials.TryGetValue("password", out var password) is false)
        {
            throw new InvalidOperationException($"Playlist download '{playlist.Name}' must contain username and password query parameters.");
        }

        var primary = playlist.M3u.Servers?.Origins[0] ?? new Uri(playlistUri.GetLeftPart(UriPartial.Authority));

        return new ProxySource(playlist.Name, playlist.M3u, playlist.Epg, primary, username.ToString(), password.ToString()) { VodInfo = playlist.VodInfo, LogoUrl = playlist.LogoUrl, LogoFile = playlist.LogoFile };
    }
}
