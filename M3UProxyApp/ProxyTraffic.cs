using System.Collections.Concurrent;
using System.Diagnostics;
using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp.LocalVod;
using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp;

internal sealed class ProxyTraffic(TimeProvider? clock = null)
{
    private const int HistoryMinutes = 60;
    private const int TransferHistorySeconds = 60;
    private const int RecentFileTransferLimit = 12;
    private static readonly object CacheHitKey = new();
    private static readonly TimeSpan recentFileTransferLifetime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan localMovieIdleTimeout = TimeSpan.FromSeconds(30);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly object sync = new();
    private readonly object transferSync = new();
    private readonly object fileTransferSync = new();
    private readonly object localMovieSync = new();
    private readonly TrafficMinute[] minutes = new TrafficMinute[HistoryMinutes];
    private readonly (long Second, long Bytes)[] transferSeconds = new (long, long)[TransferHistorySeconds + 1];
    private readonly ConcurrentDictionary<long, ActiveStream> streams = new();
    private readonly Dictionary<(LocalMoviePlaylist Playlist, int MovieId, ClientDetails Client), LocalMovieActivity> localMovies = [];
    private readonly HashSet<FileTransfer> fileTransfers = [];
    private readonly List<(FileTransferStatus Status, long Finished)> recentFileTransfers = new(RecentFileTransferLimit);
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly long transferStarted = (clock ?? TimeProvider.System).GetTimestamp();
    private long nextStreamId;
    private long responses;
    private long errors;
    private double totalResponseMilliseconds;
    private int inFlight;

    public ActiveStream TrackStream(ProxySource source, StreamIdentity identity, ClientDetails client, bool isDownload)
    {
        var id = Interlocked.Increment(ref nextStreamId);
        var stream = new ActiveStream(source, identity, client, isDownload, () => streams.TryRemove(id, out _));
        streams[id] = stream;

        return stream;
    }

    public IReadOnlyList<ActiveStream> GetActiveStreams() => streams.Values.OrderBy(stream => stream.Started).ToArray();

    public Action TrackLocalMovie(LocalMoviePlaylist playlist, MovieFile movie, ClientDetails client)
    {
        var key = (playlist, movie.Id, client);
        LocalMovieActivity activity;

        lock (localMovieSync)
        {
            RemoveIdleLocalMovies();

            if (localMovies.TryGetValue(key, out var existing))
            {
                activity = existing;
            }
            else
            {
                activity = new LocalMovieActivity(movie.Details.Title, time.GetTimestamp());
                localMovies.Add(key, activity);
            }

            activity.Requests++;
        }

        return () =>
        {
            lock (localMovieSync)
            {
                activity.Requests--;
                activity.LastCompleted = time.GetTimestamp();
            }
        };
    }

    public LocalMovieStatus[] GetLocalMovies()
    {
        lock (localMovieSync)
        {
            RemoveIdleLocalMovies();

            return localMovies.OrderBy(entry => entry.Value.Started).Select(entry => new LocalMovieStatus(
                entry.Key.Playlist.Name, entry.Key.MovieId, entry.Value.Title, entry.Key.Client,
                (long)time.GetElapsedTime(entry.Value.Started).TotalSeconds, entry.Value.Requests == 0)).ToArray();
        }
    }

    private void RemoveIdleLocalMovies()
    {
        foreach (var key in localMovies.Where(entry => entry.Value.Requests == 0 &&
                     time.GetElapsedTime(entry.Value.LastCompleted) >= localMovieIdleTimeout).Select(entry => entry.Key).ToArray())
        {
            localMovies.Remove(key);
        }
    }

    private sealed class LocalMovieActivity(string title, long started)
    {
        public string Title { get; } = title;
        public long Started { get; } = started;
        public int Requests { get; set; }
        public long LastCompleted { get; set; }
    }

    public FileTransfer TrackFile(string playlist, string kind, string source, ClientDetails? client = null)
    {
        var transfer = new FileTransfer(playlist, kind, source, client, FinishFileTransfer);

        lock (fileTransferSync)
        {
            fileTransfers.Add(transfer);
        }

        return transfer;
    }

    public IReadOnlyList<FileTransferStatus> GetFileTransfers()
    {
        lock (fileTransferSync)
        {
            recentFileTransfers.RemoveAll(entry => Stopwatch.GetElapsedTime(entry.Finished) >= recentFileTransferLifetime);

            return [.. fileTransfers.OrderBy(transfer => transfer.Started).Select(transfer => transfer.GetStatus(false)), .. recentFileTransfers.Select(entry => entry.Status).Reverse()];
        }
    }

    private void FinishFileTransfer(FileTransfer transfer, bool completed)
    {
        lock (fileTransferSync)
        {
            if (fileTransfers.Remove(transfer) is false || completed is false)
            {
                return;
            }

            var status = transfer.GetStatus(true);
            recentFileTransfers.RemoveAll(entry => entry.Status.Playlist == status.Playlist && entry.Status.Kind == status.Kind && entry.Status.Source == status.Source && entry.Status.Client == status.Client);

            if (recentFileTransfers.Count is RecentFileTransferLimit)
            {
                recentFileTransfers.RemoveAt(0);
            }

            recentFileTransfers.Add((status, Stopwatch.GetTimestamp()));
        }
    }

    public static void MarkCacheHit(HttpContext context) => context.Items[CacheHitKey] = true;

    public async Task TrackMediaAsync(HttpContext context, Func<Task> send)
    {
        var body = context.Response.Body;
        context.Response.Body = new MediaTransferStream(body, RecordMediaBytes);

        try
        {
            await send();
        }
        finally
        {
            context.Response.Body = body;
        }
    }

    public long[] GetMediaBytesPerSecond()
    {
        lock (transferSync)
        {
            var history = new long[TransferHistorySeconds];
            var current = (long)time.GetElapsedTime(transferStarted).TotalSeconds;
            var first = Math.Max(0, current - TransferHistorySeconds);

            for (var second = first; second < current; second++)
            {
                var entry = transferSeconds[second % transferSeconds.Length];
                history[second - current + TransferHistorySeconds] = entry.Second == second ? entry.Bytes : 0;
            }

            return history;
        }
    }

    private void RecordMediaBytes(int bytes)
    {
        lock (transferSync)
        {
            var second = (long)time.GetElapsedTime(transferStarted).TotalSeconds;
            var index = second % transferSeconds.Length;
            var entry = transferSeconds[index];
            transferSeconds[index] = (second, entry.Second == second ? entry.Bytes + bytes : bytes);
        }
    }

    public async Task TrackAsync(HttpContext context, RequestDelegate next)
    {
        Interlocked.Increment(ref inFlight);
        var requestStarted = Stopwatch.GetTimestamp();
        context.Response.OnStarting(() =>
        {
            RecordResponse(context.Response.StatusCode, Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds, context.Items.ContainsKey(CacheHitKey));

            return Task.CompletedTask;
        });

        try
        {
            await next(context);
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    public TrafficSnapshot GetSnapshot(DateTimeOffset now)
    {
        var latest = now.ToUnixTimeSeconds() / 60;
        var first = latest - HistoryMinutes + 1;

        lock (sync)
        {
            var history = new TrafficMinute[HistoryMinutes];

            for (var index = 0; index < history.Length; index++)
            {
                var minute = first + index;
                var entry = minutes[minute % HistoryMinutes];
                history[index] = entry.Minute == minute ? entry : new TrafficMinute(minute, 0, 0, 0);
            }

            return new TrafficSnapshot(responses, errors, Volatile.Read(ref inFlight), responses is 0 ? null : totalResponseMilliseconds / responses, (long)Stopwatch.GetElapsedTime(started).TotalSeconds, history);
        }
    }

    private void RecordResponse(int statusCode, double elapsedMilliseconds, bool cacheHit)
    {
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        var index = minute % HistoryMinutes;
        var error = statusCode >= 400;

        lock (sync)
        {
            var previous = minutes[index];
            var entry = previous.Minute == minute ? previous : new TrafficMinute(minute, 0, 0, 0);
            minutes[index] = entry with
            {
                Responses = entry.Responses + 1,
                Errors = entry.Errors + (error ? 1 : 0),
                CacheHits = entry.CacheHits + (cacheHit && error is false ? 1 : 0)
            };
            responses++;
            errors += error ? 1 : 0;
            totalResponseMilliseconds += elapsedMilliseconds;
        }
    }
}

internal readonly record struct TrafficMinute(long Minute, long Responses, long Errors, long CacheHits);

internal sealed record TrafficSnapshot(long Responses, long Errors, int InFlight, double? AverageResponseMilliseconds, long UptimeSeconds, IReadOnlyList<TrafficMinute> History);
internal sealed record LocalMovieStatus(string Playlist, int MovieId, string Title, ClientDetails Client, long ElapsedSeconds, bool WaitingForRequest);

internal sealed class ActiveStream(ProxySource source, StreamIdentity identity, ClientDetails client, bool isDownload, Action finish) : IProgress<DownloadProgress>, IDisposable
{
    private DownloadProgress? progress;

    public ProxySource Source { get; } = source;
    public StreamIdentity Identity { get; } = identity;
    public ClientDetails Client { get; } = client;
    public bool IsDownload { get; } = isDownload;
    public long Started { get; } = Stopwatch.GetTimestamp();
    public bool TracksTransfer => IsDownload || Identity.Kind is "Movie" or "Series";
    public DownloadProgress? Progress => Volatile.Read(ref progress);

    public void Report(DownloadProgress value) => Volatile.Write(ref progress, value);

    public void Dispose() => finish();
}

internal sealed class FileTransfer(string playlist, string kind, string source, ClientDetails? client, Action<FileTransfer, bool> finish) : IProgress<DownloadProgress>, IDisposable
{
    private DownloadProgress? progress;

    public long Started { get; } = Stopwatch.GetTimestamp();

    public void Report(DownloadProgress value) => Volatile.Write(ref progress, value);

    public void Complete() => finish(this, true);

    public void Dispose() => finish(this, false);

    public FileTransferStatus GetStatus(bool completed)
    {
        var current = Volatile.Read(ref progress);

        return new FileTransferStatus(playlist, kind, source, client, current?.BytesReceived, current?.TotalBytes, (long)Stopwatch.GetElapsedTime(Started).TotalSeconds, completed);
    }
}

internal sealed record FileTransferStatus(string Playlist, string Kind, string Source, ClientDetails? Client, long? BytesTransferred, long? TotalBytes, long ElapsedSeconds, bool Completed);
