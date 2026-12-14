using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DotNetLab.M3UProxy;
using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp;

internal sealed class MetadataRequests(ProxySource source, ChromeContentClient chromeClient, Uri publicBaseUri, MetadataCache cache)
{
    private const int PendingLimit = 16;
    private const string MovieAction = "get_vod_info";
    private const string SeriesAction = "get_series_info";
    private static readonly string[] artworkProperties = ["movie_image", "cover_big", "cover", "stream_icon"];
    private readonly object sync = new();
    private readonly SemaphoreSlim upstream = new(1, 1);
    private readonly Dictionary<object, PendingRequest> pending = [];
    private readonly Queue<long> recentStarts = new();
    private long lastHeaderAttempt;
    private long upstreamRateLimits;
    private long cooldownStarted;
    private TimeSpan cooldown;
    private string? lastRetryAfter;

    public bool LimitsMovies => source.VodInfo.IntervalMilliseconds > 0;

    public Task<MetadataReply>? TryGetAsync(HttpRequest request, Uri uri, CancellationToken cancellationToken)
    {
        var actions = request.Query["action"];
        var paced = LimitsMovies && actions.Any(action => string.Equals(action, MovieAction, StringComparison.OrdinalIgnoreCase));
        var action = actions.Count is 1 ? actions[0] : null;
        var cacheKey = action is MovieAction or SeriesAction ? GetCacheKey(request, action) : null;
        var lifetime = cacheKey is { } lookup ? cache.GetLifetime(source, lookup.Action) : 0;

        return paced || lifetime > 0 ? GetAsync(uri, UpstreamRequestFactory.CreateHeaders(request), cacheKey, lifetime, paced, cancellationToken) : null;
    }

    private async Task<MetadataReply> GetAsync(Uri uri, IReadOnlyDictionary<string, string> headers, MetadataKey? cacheKey, int lifetime, bool paced, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (object?)cacheKey ?? new object();
        var cacheGeneration = cache.Generation;
        PendingRequest entry;
        bool owner;

        lock (sync)
        {
            if (lifetime > 0 && cacheKey is { } lookup && cache.Get(lookup) is { } cached)
            {
                return cached with { Local = true, CacheHit = true };
            }

            var remaining = paced ? GetCooldown() : TimeSpan.Zero;

            if (remaining > TimeSpan.Zero)
            {
                return RateLimited(remaining);
            }

            owner = pending.TryGetValue(key, out var existing) is false;

            if (owner && paced && pending.Values.Count(request => request.Paced) >= PendingLimit)
            {
                return RateLimited(TimeSpan.FromMilliseconds(source.VodInfo.IntervalMilliseconds));
            }

            entry = existing ?? new PendingRequest(paced);
            pending[key] = entry;
            entry.Waiters++;
        }

        if (owner)
        {
            _ = CompleteAsync(key, cacheKey, lifetime, cacheGeneration, entry, uri, headers);
        }

        try
        {
            var reply = await entry.Completion.Task.WaitAsync(cancellationToken);

            return owner ? reply : reply with { Local = true };
        }
        finally
        {
            Task? cancellation = null;

            lock (sync)
            {
                entry.Waiters--;

                if (entry.Waiters is 0 && RemovePending(key, entry))
                {
                    cancellation = entry.Cancellation = entry.Stopping.CancelAsync();
                }
            }

            if (cancellation is not null)
            {
                await ((Task)entry.Completion.Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    public VodInfoStatus GetStatus()
    {
        lock (sync)
        {
            TrimRecentStarts();

            return new VodInfoStatus(source.Name, recentStarts.Count, upstreamRateLimits, pending.Values.Count(entry => entry.Paced && entry.Started is false), Seconds(GetCooldown()), lastRetryAfter);
        }
    }

    private async Task CompleteAsync(object key, MetadataKey? cacheKey, int lifetime, long cacheGeneration, PendingRequest entry, Uri uri, IReadOnlyDictionary<string, string> headers)
    {
        try
        {
            var reply = entry.Paced ? await SendPacedAsync(entry, uri, headers, entry.Stopping.Token) : await FetchAsync(uri, headers, false, entry.Stopping.Token);
            var description = lifetime > 0 && cache.CanFit(reply) ? ReadCacheMetadata(reply, source, cacheKey?.Action is SeriesAction) : null;

            lock (sync)
            {
                if (RemovePending(key, entry) && cacheKey is { } lookup && description is not null)
                {
                    cache.Store(lookup, reply, lifetime, cacheGeneration, description);
                }

                entry.Completion.SetResult(reply);
            }
        }
        catch (OperationCanceledException) when (entry.Stopping.IsCancellationRequested)
        {
            lock (sync)
            {
                RemovePending(key, entry);
                entry.Completion.SetCanceled(entry.Stopping.Token);
            }
        }
        catch (Exception exception)
        {
            lock (sync)
            {
                RemovePending(key, entry);
                entry.Completion.SetException(exception);
                _ = entry.Completion.Task.Exception;
            }
        }
        finally
        {
            await (entry.Cancellation ?? Task.CompletedTask);
            entry.Stopping.Dispose();
        }
    }

    private async Task<MetadataReply> SendPacedAsync(PendingRequest entry, Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        await upstream.WaitAsync(cancellationToken);

        try
        {
            TimeSpan delay;

            lock (sync)
            {
                var remaining = GetCooldown();

                if (remaining > TimeSpan.Zero)
                {
                    return RateLimited(remaining);
                }

                delay = lastHeaderAttempt is 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(source.VodInfo.IntervalMilliseconds) - Stopwatch.GetElapsedTime(lastHeaderAttempt);
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), cancellationToken);
            }

            lock (sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entry.Started = true;
                TrimRecentStarts();
                recentStarts.Enqueue(Stopwatch.GetTimestamp());
            }

            return await FetchAsync(uri, headers, true, cancellationToken);
        }
        finally
        {
            upstream.Release();
        }
    }

    private async Task<MetadataReply> FetchAsync(Uri uri, IReadOnlyDictionary<string, string> headers, bool paced, CancellationToken cancellationToken)
    {
        await using var response = await OpenAsync(uri, headers, paced, cancellationToken);
        var retryAfter = response.Headers.GetValueOrDefault("retry-after");

        if (paced && response.StatusCode is 429)
        {
            retryAfter = RecordRateLimit(retryAfter);
        }

        var bytes = await response.ReadAllBytesAsync(cancellationToken);
        var content = M3UContentRewriter.Rewrite(Encoding.UTF8.GetString(bytes), source.ServerUrls, publicBaseUri);
        CacheControlHeaderValue.TryParse(response.Headers.GetValueOrDefault("cache-control"), out var policy);
        var maxAge = policy?.SharedMaxAge ?? policy?.MaxAge;
        var allowsStorage = policy is null or { NoStore: false, NoCache: false, Private: false };

        return new MetadataReply(response.StatusCode, response.Headers.GetValueOrDefault("content-type") ?? "application/json; charset=utf-8", content, retryAfter, AllowsStorage: allowsStorage, MaxAge: maxAge);
    }

    private async Task<ChromeContentResponse> OpenAsync(Uri uri, IReadOnlyDictionary<string, string> headers, bool paced, CancellationToken cancellationToken)
    {
        try
        {
            return await chromeClient.OpenAsync(uri, source.Servers, headers, cancellationToken);
        }
        finally
        {
            if (paced)
            {
                lastHeaderAttempt = Stopwatch.GetTimestamp();
            }
        }
    }

    private string RecordRateLimit(string? header)
    {
        lock (sync)
        {
            upstreamRateLimits++;
            var parsed = RetryConditionHeaderValue.TryParse(header, out var value) ? value : null;
            lastRetryAfter = parsed?.ToString();
            cooldown = parsed?.Delta ?? (parsed?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(source.VodInfo.CooldownSeconds));
            cooldownStarted = Stopwatch.GetTimestamp();

            return lastRetryAfter ?? Seconds(cooldown).ToString(CultureInfo.InvariantCulture);
        }
    }

    private TimeSpan GetCooldown() => cooldownStarted is 0 ? TimeSpan.Zero : cooldown - Stopwatch.GetElapsedTime(cooldownStarted);

    private void TrimRecentStarts()
    {
        while (recentStarts.TryPeek(out var started) && Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMinutes(1))
        {
            recentStarts.Dequeue();
        }
    }

    private bool RemovePending(object key, PendingRequest entry) => pending.GetValueOrDefault(key) == entry && pending.Remove(key);

    private MetadataKey? GetCacheKey(HttpRequest request, string action)
    {
        var query = request.Query;
        var idParameter = action is MovieAction ? "vod_id" : "series_id";
        var ids = query[idParameter];
        var id = ids.Count is 1 ? ids[0] : null;
        var standardLookup = query.Count is 4 && query.Keys.All(key => key == idParameter || key is "username" or "password" or "action") && query["username"].Count is 1 && query["password"].Count is 1;

        return HttpMethods.IsGet(request.Method) && request.Path.Value is "/player_api.php" && request.Headers.ContainsKey("Range") is false && standardLookup && id is { Length: > 0 and <= 24 } && id.All(char.IsAsciiDigit) ? new MetadataKey(source, action, id) : null;
    }

    internal static CachedMetadataDescription? ReadCacheMetadata(MetadataReply reply, ProxySource source, bool series)
    {
        if (reply.Status is not 200 || reply.AllowsStorage is false || reply.MaxAge is { Ticks: <= 0 })
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(reply.Content);
            var root = json.RootElement;
            var info = GetObject(root, "info");
            var movie = GetObject(root, "movie_data");
            var episodes = GetProperty(root, "episodes");

            if (info.ValueKind is not JsonValueKind.Object && movie.ValueKind is not JsonValueKind.Object && episodes.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                return null;
            }

            var title = ReadTitle(info, "name") ?? ReadTitle(movie, "name") ?? ReadTitle(info, "title") ?? ReadTitle(movie, "title") ?? ReadTitle(root, "name") ?? ReadTitle(root, "title");
            var artwork = ReadArtwork(info, source) ?? ReadArtwork(movie, source) ?? ReadArtwork(root, source);

            return new CachedMetadataDescription(title, series ? ReadEpisodes(episodes, source) : null, artwork);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement GetObject(JsonElement json, string property) =>
        GetProperty(json, property) is { ValueKind: JsonValueKind.Object } value ? value : default;

    private static JsonElement GetProperty(JsonElement json, string property) =>
        json.ValueKind is JsonValueKind.Object && json.TryGetProperty(property, out var value) ? value : default;

    private static string? ReadTitle(JsonElement json, string property)
    {
        var value = GetProperty(json, property);

        return value.ValueKind is JsonValueKind.String ? StreamLabel.Readable(value.GetString()) : null;
    }

    private static string? ReadArtwork(JsonElement item, ProxySource source)
    {
        foreach (var property in artworkProperties)
        {
            var value = GetProperty(item, property);

            if (value.ValueKind is JsonValueKind.String && LogoAddress.ReadUrl(value.GetString(), source.Username, source.Password) is { } artwork)
            {
                return artwork;
            }
        }

        return null;
    }

    private static Dictionary<string, CachedEpisode> ReadEpisodes(JsonElement seasons, ProxySource source)
    {
        var episodes = new Dictionary<string, CachedEpisode>(StringComparer.Ordinal);

        if (seasons.ValueKind is JsonValueKind.Object)
        {
            foreach (var season in seasons.EnumerateObject())
            {
                var number = int.TryParse(season.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : (int?)null;
                AddEpisodes(season.Value, number, episodes, source);
            }
        }
        else
        {
            AddEpisodes(seasons, null, episodes, source);
        }

        return episodes;
    }

    private static void AddEpisodes(JsonElement items, int? season, Dictionary<string, CachedEpisode> episodes, ProxySource source)
    {
        if (items.ValueKind is not JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind is JsonValueKind.Array)
            {
                foreach (var episode in item.EnumerateArray())
                {
                    AddEpisode(episode, season, episodes, source);
                }
            }
            else
            {
                AddEpisode(item, season, episodes, source);
            }
        }
    }

    private static void AddEpisode(JsonElement item, int? season, Dictionary<string, CachedEpisode> episodes, ProxySource source)
    {
        var id = ReadNumber(GetProperty(item, "id")) ?? ReadNumber(GetProperty(item, "stream_id"));

        if (id is not { Length: > 0 and <= 24 } || id.All(char.IsAsciiDigit) is false)
        {
            return;
        }

        var title = ReadTitle(item, "title") ?? ReadTitle(item, "name");
        var artwork = ReadArtwork(GetObject(item, "info"), source) ?? ReadArtwork(item, source);
        episodes.TryAdd(id, new CachedEpisode(title, ReadIndex(item, "season") ?? season, ReadIndex(item, "episode_num"), artwork));
    }

    private static int? ReadIndex(JsonElement item, string property) => int.TryParse(ReadNumber(GetProperty(item, property)), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static string? ReadNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };

    private static long Seconds(TimeSpan duration) => Math.Max(0, (long)Math.Ceiling(duration.TotalSeconds));

    private static MetadataReply RateLimited(TimeSpan delay) => new(429, "text/plain; charset=utf-8", "Movie details are temporarily rate limited. Try again later.", Seconds(delay).ToString(CultureInfo.InvariantCulture), true);

    private sealed class PendingRequest(bool paced)
    {
        public bool Paced { get; } = paced;
        public CancellationTokenSource Stopping { get; } = new();
        public TaskCompletionSource<MetadataReply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Cancellation { get; set; }
        public int Waiters { get; set; }
        public bool Started { get; set; }
    }
}

internal sealed record VodInfoStatus(string Playlist, int RequestsLastMinute, long UpstreamRateLimits, int Queued, long CooldownSeconds, string? LastRetryAfter);
