using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp;

internal sealed class ProxyTraffic
{
    private const int HistoryMinutes = 60;
    private readonly object sync = new();
    private readonly TrafficMinute[] minutes = new TrafficMinute[HistoryMinutes];
    private readonly ConcurrentDictionary<long, ActiveStream> streams = new();
    private readonly long started = Stopwatch.GetTimestamp();
    private long nextStreamId;
    private long responses;
    private long errors;
    private double totalResponseMilliseconds;
    private int inFlight;

    public IDisposable TrackStream(ProxySource source, StreamIdentity identity)
    {
        var id = Interlocked.Increment(ref nextStreamId);
        streams[id] = new ActiveStream(source, identity, Stopwatch.GetTimestamp());

        return new StreamRegistration(streams, id);
    }

    public IReadOnlyList<ActiveStream> GetActiveStreams() => streams.Values.OrderBy(stream => stream.Started).ToArray();

    public async Task TrackAsync(HttpContext context, RequestDelegate next)
    {
        Interlocked.Increment(ref inFlight);
        var requestStarted = Stopwatch.GetTimestamp();
        context.Response.OnStarting(() =>
        {
            RecordResponse(context.Response.StatusCode, Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds);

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
                history[index] = entry.Minute == minute ? entry : new TrafficMinute(minute, 0, 0);
            }

            return new TrafficSnapshot(responses, errors, Volatile.Read(ref inFlight), responses is 0 ? null : totalResponseMilliseconds / responses, (long)Stopwatch.GetElapsedTime(started).TotalSeconds, history);
        }
    }

    private void RecordResponse(int statusCode, double elapsedMilliseconds)
    {
        var minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        var index = minute % HistoryMinutes;
        var error = statusCode >= 400;

        lock (sync)
        {
            var entry = minutes[index];

            if (entry.Minute != minute)
            {
                entry = new TrafficMinute(minute, 0, 0);
            }

            minutes[index] = entry with { Responses = entry.Responses + 1, Errors = entry.Errors + (error ? 1 : 0) };
            responses++;
            errors += error ? 1 : 0;
            totalResponseMilliseconds += elapsedMilliseconds;
        }
    }

    private sealed class StreamRegistration(ConcurrentDictionary<long, ActiveStream> streams, long id) : IDisposable
    {
        public void Dispose() => streams.TryRemove(id, out _);
    }
}

internal readonly record struct TrafficMinute(long Minute, long Responses, long Errors);

internal sealed record TrafficSnapshot(long Responses, long Errors, int InFlight, double? AverageResponseMilliseconds, long UptimeSeconds, IReadOnlyList<TrafficMinute> History);

internal sealed record ActiveStream(ProxySource Source, StreamIdentity Identity, long Started);
