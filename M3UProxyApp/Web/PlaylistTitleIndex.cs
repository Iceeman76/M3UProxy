namespace DotNetLab.M3UProxyApp.Web;

internal sealed class PlaylistTitleIndex
{
    private readonly Dictionary<ProxySource, PlaylistTitles> cache = [];
    private readonly SemaphoreSlim readLock = new(1, 1);

    public async Task<IReadOnlyDictionary<StreamIdentity, string>> GetTitlesAsync(ProxySource source, CancellationToken cancellationToken)
    {
        await readLock.WaitAsync(cancellationToken);

        try
        {
            var file = new FileInfo(source.Playlist.FilePath);

            if (file.Exists is false)
            {
                cache.Remove(source);

                return new Dictionary<StreamIdentity, string>();
            }

            if (cache.TryGetValue(source, out var cached) && cached.Modified == file.LastWriteTimeUtc && cached.Length == file.Length)
            {
                return cached.Titles;
            }

            var modified = file.LastWriteTimeUtc;
            var length = file.Length;
            var titles = await ReadTitlesAsync(source, cancellationToken);
            cache[source] = new PlaylistTitles(modified, length, titles);

            return titles;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new Dictionary<StreamIdentity, string>();
        }
        finally
        {
            readLock.Release();
        }
    }

    private static async Task<IReadOnlyDictionary<StreamIdentity, string>> ReadTitlesAsync(ProxySource source, CancellationToken cancellationToken)
    {
        var titles = new Dictionary<StreamIdentity, string>();
        await using var file = new FileStream(source.Playlist.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        using var reader = new StreamReader(file);
        string? title = null;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            var entry = line.Trim();

            if (entry.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                title = ReadTitle(entry);
            }
            else if (entry.Length > 0 && entry[0] is not '#')
            {
                if (title is not null && Uri.TryCreate(source.UpstreamBaseUri, entry, out var uri) && uri.Scheme == source.UpstreamBaseUri.Scheme && uri.Authority.Equals(source.UpstreamBaseUri.Authority, StringComparison.OrdinalIgnoreCase) && StreamIdentity.FromPath(uri.AbsolutePath, source) is { } identity)
                {
                    titles.TryAdd(identity, title);
                }

                title = null;
            }
        }

        return titles;
    }

    private static string? ReadTitle(string entry)
    {
        var quoted = false;

        for (var index = "#EXTINF:".Length; index < entry.Length; index++)
        {
            if (entry[index] is '"')
            {
                quoted = !quoted;
            }
            else if (entry[index] is ',' && quoted is false)
            {
                var title = entry[(index + 1)..].Trim();

                return title.Length > 0 && title.Contains("://", StringComparison.Ordinal) is false ? title : null;
            }
        }

        return null;
    }

    private sealed record PlaylistTitles(DateTime Modified, long Length, IReadOnlyDictionary<StreamIdentity, string> Titles);
}
