using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp;

internal sealed class MetadataCache : IDisposable
{
    private const int PageSize = 25;
    private readonly object sync = new();
    private readonly Dictionary<MetadataKey, LinkedListNode<Entry>> entries = [];
    private readonly LinkedList<Entry> recency = new();
    private readonly MetadataCacheOptions options;
    private readonly TimeProvider time;
    private readonly long maxBytes;
    private readonly Dictionary<ProxySource, string> sourceIds;
    private readonly bool hasDiskFolder;
    private MetadataCacheStorage? storage;
    private long storedBytes;
    private long generation;

    public MetadataCache(MetadataCacheOptions options, string? folder, IReadOnlyList<ProxySource> sources, Uri publicBaseUri, ILogger logger, TimeProvider? timeProvider = null)
    {
        this.options = options;
        time = timeProvider ?? TimeProvider.System;
        maxBytes = options.MaxSizeMiB * 1024L * 1024;
        sourceIds = sources.ToDictionary(source => source, source => MetadataCacheStorage.SourceId(source, publicBaseUri));
        if (string.IsNullOrWhiteSpace(folder) is false)
        {
            hasDiskFolder = true;
            storage = MetadataCacheStorage.Open(folder, logger);
        }

        if (options.Enabled && storage is { } disk)
        {
            Restore(disk);
        }
    }

    public long Generation => Volatile.Read(ref generation);

    public bool Clear()
    {
        lock (sync)
        {
            entries.Clear();
            recency.Clear();
            storedBytes = 0;
            Interlocked.Increment(ref generation);

            return storage?.Clear() ?? (hasDiskFolder is false);
        }
    }

    public int GetLifetime(ProxySource source, string action) =>
        options.Enabled ? (action is "get_vod_info" ? source.VodInfo.CacheMinutes : null) ?? options.MaxAgeMinutes : 0;

    public bool CanFit(MetadataReply reply) => reply.Content.Length * (long)sizeof(char) <= maxBytes;

    public MetadataCacheStatus GetStatus()
    {
        lock (sync)
        {
            var now = time.GetTimestamp();
            var movies = 0;
            var series = 0;
            long? oldest = null;
            long? newest = null;
            var node = recency.First;

            while (node is not null)
            {
                var next = node.Next;
                var age = GetAge(node.Value, now);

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

            if (IsFresh(node.Value) is false)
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
                return new StreamLabel(movie.Value.Description.Title, ArtworkUrl: movie.Value.Description.ArtworkUrl);
            }

            if (identity.Kind is "Series")
            {
                for (var node = recency.Last; node is not null; node = node.Previous)
                {
                    var entry = node.Value;

                    if (entry.Key.Action is "get_series_info" && entry.Key.Source == source && IsFresh(entry) && entry.Description.Episodes?.GetValueOrDefault(identity.Id) is { } episode)
                    {
                        return episode.GetLabel(entry.Description);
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
            var now = time.GetTimestamp();
            var remaining = (page - 1L) * PageSize;
            var items = new List<MetadataCacheItem>(PageSize);

            for (var node = recency.Last; node is not null; node = node.Previous)
            {
                var entry = node.Value;
                var age = GetAge(entry, now);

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
        var bytes = GetSize(key, reply, description);
        var lifetime = TimeSpan.FromMinutes(lifetimeMinutes);

        if (reply.MaxAge is { } maxAge && maxAge < lifetime)
        {
            lifetime = maxAge;
        }

        if (bytes > maxBytes || lifetime <= TimeSpan.Zero)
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

            var started = time.GetTimestamp();
            string? fileName = null;

            if (storage is { } disk)
            {
                var sourceId = sourceIds[key.Source];
                var name = MetadataCacheStorage.FileName(sourceId, key.Action, key.Id);
                var diskBytes = disk.Write(name, new PersistedMetadata(sourceId, key.Action, key.Id, reply, time.GetUtcNow(), lifetime), maxBytes);

                if (diskBytes > 0)
                {
                    fileName = name;
                    bytes = Math.Max(bytes, diskBytes);
                }
            }

            Add(new Entry(key, reply, started, TimeSpan.Zero, lifetime, bytes, description, fileName));
        }
    }

    private void Restore(MetadataCacheStorage disk)
    {
        var sources = sourceIds.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

        foreach (var file in disk.GetFiles())
        {
            if (disk.Read(file, maxBytes) is not ({ } entry, var diskBytes) || sources.TryGetValue(entry.SourceId, out var source) is false
                || entry.Action is not ("get_vod_info" or "get_series_info")
                || file.Name.Equals(MetadataCacheStorage.FileName(entry.SourceId, entry.Action, entry.Id), StringComparison.Ordinal) is false)
            {
                disk.Delete(file.Name);
                continue;
            }

            var started = time.GetTimestamp();
            var age = time.GetUtcNow() - entry.StoredAt;
            var configuredLifetime = TimeSpan.FromMinutes(GetLifetime(source, entry.Action));
            var lifetime = entry.Lifetime < configuredLifetime ? entry.Lifetime : configuredLifetime;

            if (age < TimeSpan.Zero || age >= lifetime || MetadataRequests.ReadCacheMetadata(entry.Reply, source, entry.Action is "get_series_info") is not { } description)
            {
                disk.Delete(file.Name);
                continue;
            }

            var key = new MetadataKey(source, entry.Action, entry.Id);
            var bytes = Math.Max(diskBytes, GetSize(key, entry.Reply, description));

            if (bytes > maxBytes)
            {
                disk.Delete(file.Name);
                continue;
            }

            Add(new Entry(key, entry.Reply, started, age, lifetime, bytes, description, file.Name));
        }
    }

    private void Add(Entry entry)
    {
        while (storedBytes + entry.Bytes > maxBytes && recency.First is { } oldest)
        {
            Remove(oldest);
        }

        entries.Add(entry.Key, recency.AddLast(entry));
        storedBytes += entry.Bytes;
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        entries.Remove(node.Value.Key);
        recency.Remove(node);
        storedBytes -= node.Value.Bytes;

        if (node.Value.FileName is { } fileName)
        {
            storage?.Delete(fileName);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            storage?.Dispose();
            storage = null;
        }
    }

    private bool IsFresh(Entry entry) => GetAge(entry, time.GetTimestamp()) < entry.Lifetime;

    private TimeSpan GetAge(Entry entry, long now) => entry.InitialAge + time.GetElapsedTime(entry.Started, now);

    private static long GetSize(MetadataKey key, MetadataReply reply, CachedMetadataDescription description) =>
        (reply.Content.Length + (long)reply.ContentType.Length + key.Id.Length + (description.Title?.Length ?? 0) + (description.ArtworkUrl?.Length ?? 0)) * sizeof(char)
        + (description.Episodes?.Sum(episode => 64L + (episode.Key.Length + (episode.Value.Title?.Length ?? 0) + (episode.Value.ArtworkUrl?.Length ?? 0)) * sizeof(char)) ?? 0);

    private sealed record Entry(MetadataKey Key, MetadataReply Reply, long Started, TimeSpan InitialAge, TimeSpan Lifetime, long Bytes, CachedMetadataDescription Description, string? FileName);
}

internal sealed record CachedMetadataDescription(string? Title, IReadOnlyDictionary<string, CachedEpisode>? Episodes, string? ArtworkUrl = null);

internal sealed record CachedEpisode(string? Title, int? Season, int? Number, string? ArtworkUrl)
{
    public StreamLabel GetLabel(CachedMetadataDescription series)
    {
        var numbering = (Season, Number) switch
        {
            ({ } season, { } episode) => $"S{season:D2}E{episode:D2}",
            (null, { } episode) => $"Episode {episode}",
            _ => null
        };
        var title = series.Title ?? Title;
        var detailTitle = Title == title ? null : Title;
        var detail = numbering is not null && detailTitle is not null ? $"{numbering} · {detailTitle}" : numbering ?? detailTitle;

        return new StreamLabel(title, detail, ArtworkUrl ?? series.ArtworkUrl);
    }
}

internal readonly record struct MetadataKey(ProxySource Source, string Action, string Id);

internal sealed record MetadataCacheStatus(long UsedBytes, long LimitBytes, int MovieEntries, int SeriesEntries, long? OldestAgeSeconds, long? NewestAgeSeconds);

internal sealed record MetadataCachePage(IReadOnlyList<MetadataCacheItem> Items, bool HasNext);

internal sealed record MetadataCacheItem(string? Title, string Playlist, string Kind, string Id, long AgeSeconds);

internal sealed record MetadataReply(int Status, string ContentType, string Content, string? RetryAfter, bool Local = false, bool AllowsStorage = true, TimeSpan? MaxAge = null)
{
    public bool CacheHit { get; init; }
}
