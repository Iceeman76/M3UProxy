using System.Diagnostics;

namespace DotNetLab.M3UProxyApp;

internal sealed class MetadataCache(MetadataCacheOptions options)
{
    private const int PageSize = 25;
    private readonly object sync = new();
    private readonly Dictionary<MetadataKey, LinkedListNode<Entry>> entries = [];
    private readonly LinkedList<Entry> recency = new();
    private readonly long maxBytes = options.MaxSizeMiB * 1024L * 1024;
    private long storedBytes;
    private long generation;

    public long Generation => Volatile.Read(ref generation);

    public void Clear()
    {
        lock (sync)
        {
            entries.Clear();
            recency.Clear();
            storedBytes = 0;
            Interlocked.Increment(ref generation);
        }
    }

    public int GetLifetime(ProxySource source, string action) =>
        options.Enabled ? (action is "get_vod_info" ? source.VodInfo.CacheMinutes : null) ?? options.MaxAgeMinutes : 0;

    public bool CanFit(MetadataReply reply) => reply.Content.Length * (long)sizeof(char) <= maxBytes;

    public MetadataCacheStatus GetStatus()
    {
        lock (sync)
        {
            var now = Stopwatch.GetTimestamp();
            var movies = 0;
            var series = 0;
            long? oldest = null;
            long? newest = null;
            var node = recency.First;

            while (node is not null)
            {
                var next = node.Next;
                var age = Stopwatch.GetElapsedTime(node.Value.Stored, now);

                if (age >= node.Value.Lifetime)
                {
                    Remove(node);
                }
                else
                {
                    if (node.Value.Key.Action is "get_vod_info")
                    {
                        movies++;
                    }
                    else
                    {
                        series++;
                    }

                    var seconds = (long)age.TotalSeconds;
                    oldest = Math.Max(oldest ?? seconds, seconds);
                    newest = Math.Min(newest ?? seconds, seconds);
                }

                node = next;
            }

            return new MetadataCacheStatus(storedBytes, maxBytes, movies, series, oldest, newest);
        }
    }

    public MetadataReply? Get(MetadataKey key)
    {
        lock (sync)
        {
            if (entries.TryGetValue(key, out var node) is false)
            {
                return null;
            }

            if (Stopwatch.GetElapsedTime(node.Value.Stored) >= node.Value.Lifetime)
            {
                Remove(node);

                return null;
            }

            recency.Remove(node);
            recency.AddLast(node);

            return node.Value.Reply;
        }
    }

    public StreamLabel? GetStreamLabel(ProxySource source, StreamIdentity identity)
    {
        lock (sync)
        {
            if (identity.Kind is "Movie" && entries.TryGetValue(new MetadataKey(source, "get_vod_info", identity.Id), out var movie) && IsFresh(movie.Value))
            {
                return new StreamLabel(movie.Value.Description.Title);
            }

            if (identity.Kind is "Series")
            {
                for (var node = recency.Last; node is not null; node = node.Previous)
                {
                    var entry = node.Value;

                    if (entry.Key.Action is "get_series_info" && entry.Key.Source == source && IsFresh(entry) && entry.Description.Episodes?.GetValueOrDefault(identity.Id) is { } episode)
                    {
                        return episode.GetLabel(entry.Description.Title);
                    }
                }
            }

            return null;
        }
    }

    public MetadataCachePage GetPage(int page)
    {
        lock (sync)
        {
            var now = Stopwatch.GetTimestamp();
            var remaining = (page - 1L) * PageSize;
            var items = new List<MetadataCacheItem>(PageSize);

            for (var node = recency.Last; node is not null; node = node.Previous)
            {
                var entry = node.Value;
                var age = Stopwatch.GetElapsedTime(entry.Stored, now);

                if (age >= entry.Lifetime)
                {
                    continue;
                }

                if (remaining > 0)
                {
                    remaining--;
                    continue;
                }

                if (items.Count is PageSize)
                {
                    return new MetadataCachePage(items, true);
                }

                var key = entry.Key;
                var kind = key.Action is "get_vod_info" ? "Movie" : "Series";
                items.Add(new MetadataCacheItem(entry.Description.Title, key.Source.Name, kind, key.Id, (long)age.TotalSeconds));
            }

            return new MetadataCachePage(items, false);
        }
    }

    public void Store(MetadataKey key, MetadataReply reply, int lifetimeMinutes, long requestGeneration, CachedMetadataDescription description)
    {
        var bytes = (reply.Content.Length + (long)reply.ContentType.Length + key.Id.Length + (description.Title?.Length ?? 0)) * sizeof(char)
            + (description.Episodes?.Sum(episode => 64L + (episode.Key.Length + (episode.Value.Title?.Length ?? 0)) * sizeof(char)) ?? 0);
        var lifetime = TimeSpan.FromMinutes(lifetimeMinutes);

        if (reply.MaxAge is { } maxAge && maxAge < lifetime)
        {
            lifetime = maxAge;
        }

        if (bytes > maxBytes)
        {
            return;
        }

        lock (sync)
        {
            if (generation.Equals(requestGeneration) is false)
            {
                return;
            }

            if (entries.TryGetValue(key, out var existing))
            {
                Remove(existing);
            }

            while (storedBytes + bytes > maxBytes && recency.First is { } oldest)
            {
                Remove(oldest);
            }

            var entry = new Entry(key, reply, Stopwatch.GetTimestamp(), lifetime, bytes, description);
            entries.Add(key, recency.AddLast(entry));
            storedBytes += bytes;
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        entries.Remove(node.Value.Key);
        recency.Remove(node);
        storedBytes -= node.Value.Bytes;
    }

    private static bool IsFresh(Entry entry) => Stopwatch.GetElapsedTime(entry.Stored) < entry.Lifetime;

    private sealed record Entry(MetadataKey Key, MetadataReply Reply, long Stored, TimeSpan Lifetime, long Bytes, CachedMetadataDescription Description);
}

internal sealed record CachedMetadataDescription(string? Title, IReadOnlyDictionary<string, CachedEpisode>? Episodes);

internal sealed record CachedEpisode(string? Title, int? Season, int? Number)
{
    public StreamLabel GetLabel(string? seriesTitle)
    {
        var numbering = (Season, Number) switch
        {
            ({ } season, { } episode) => $"S{season:D2}E{episode:D2}",
            (null, { } episode) => $"Episode {episode}",
            _ => null
        };
        var title = seriesTitle ?? Title;
        var detailTitle = Title == title ? null : Title;
        var detail = numbering is not null && detailTitle is not null ? $"{numbering} · {detailTitle}" : numbering ?? detailTitle;

        return new StreamLabel(title, detail);
    }
}

internal readonly record struct MetadataKey(ProxySource Source, string Action, string Id);

internal sealed record MetadataCacheStatus(long UsedBytes, long LimitBytes, int MovieEntries, int SeriesEntries, long? OldestAgeSeconds, long? NewestAgeSeconds);

internal sealed record MetadataCachePage(IReadOnlyList<MetadataCacheItem> Items, bool HasNext);

internal sealed record MetadataCacheItem(string? Title, string Playlist, string Kind, string Id, long AgeSeconds);

internal sealed record MetadataReply(int Status, string ContentType, string Content, string? RetryAfter, bool Local = false, bool AllowsStorage = true, TimeSpan? MaxAge = null);
