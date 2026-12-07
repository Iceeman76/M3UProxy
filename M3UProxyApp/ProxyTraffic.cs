using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp;

internal sealed class ProxyTraffic
{
    private const int HistoryMinutes = 60;
    private readonly object sync = new();
    private readonly TrafficMinute[] minutes = new TrafficMinute[HistoryMinutes];
    private readonly long started = Stopwatch.GetTimestamp();
    private long responses;
    private long errors;
    private double totalResponseMilliseconds;
    private int inFlight;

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
}

internal readonly record struct TrafficMinute(long Minute, long Responses, long Errors);

internal sealed record TrafficSnapshot(long Responses, long Errors, int InFlight, double? AverageResponseMilliseconds, long UptimeSeconds, IReadOnlyList<TrafficMinute> History);
