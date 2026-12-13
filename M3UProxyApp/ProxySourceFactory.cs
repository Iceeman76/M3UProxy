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

    private static ProxySource CreateSource(Playlist playlist)
    {
        var playlistUri = new Uri(playlist.M3u.Url, UriKind.Absolute);
        var credentials = QueryHelpers.ParseQuery(playlistUri.Query);

        if (credentials.TryGetValue("username", out var username) is false || credentials.TryGetValue("password", out var password) is false)
        {
            throw new InvalidOperationException($"Playlist download '{playlist.Name}' must contain username and password query parameters.");
        }

        return new ProxySource(playlist.Name, playlist.M3u, playlist.Epg, new Uri(playlistUri.GetLeftPart(UriPartial.Authority)), username.ToString(), password.ToString()) { VodInfo = playlist.VodInfo };
    }
}
