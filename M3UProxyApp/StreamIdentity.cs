namespace DotNetLab.M3UProxyApp;

internal readonly record struct StreamIdentity(string Kind, string Id)
{
    public static StreamIdentity? FromPath(string path, ProxySource source)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var kind = segments switch
        {
            [var category, _, _, _] => category.ToLowerInvariant() switch { "live" => "Live", "movie" => "Movie", "series" => "Series", _ => null },
            [var category, _, _, _, _, _] when category.Equals("timeshift", StringComparison.OrdinalIgnoreCase) => "Catch-up",
            [var username, var password, _] when Uri.UnescapeDataString(username) == source.Username && Uri.UnescapeDataString(password) == source.Password => "Live",
            _ => null
        };

        if (kind is null)
        {
            return null;
        }

        var lastSegment = segments[^1];
        var extension = lastSegment.LastIndexOf('.');
        var id = extension < 0 ? lastSegment : lastSegment[..extension];

        return id.Length > 0 ? new StreamIdentity(kind, id) : null;
    }
}
