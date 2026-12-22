using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp;

public static class ProxyRequestLogger
{
    private static readonly object FileSourceKey = new();
    private static readonly object FailureKey = new();
    private static readonly object LocalResponseKey = new();

    internal static string SingleLine(string value) => value.ReplaceLineEndings(" ").Replace('\v', ' ');

    internal static void SetFailure(HttpContext context, string reason) => context.Items[FailureKey] = reason;

    internal static void SetLocalResponse(HttpContext context) => context.Items[LocalResponseKey] = true;

    public static void SetFileSource(HttpContext context, string filePath, bool refreshed)
    {
        TimeSpan? age = File.Exists(filePath) ? DateTime.UtcNow - File.GetLastWriteTimeUtc(filePath) : null;
        context.Items[FileSourceKey] = new FileSource(refreshed ? "SERVER_REFRESH" : "CACHE", age);
    }

    public static Task LogAsync(HttpContext context, RequestDelegate next, IReadOnlyList<ProxySource> sources, bool serveDownloadedFiles, ILogger logger)
    {
        var source = ProxySourceResolver.Resolve(context.Request, sources);
        var requiresUpstream = source is not null && ProxyRequestDescriptor.RequiresUpstream(context.Request, serveDownloadedFiles);

        return LogAsync(context, next, source?.Name ?? "unknown", ProxyRequestDescriptor.Describe(context.Request), requiresUpstream, logger);
    }

    internal static Task LogLocalAsync(HttpContext context, RequestDelegate next, string playlist, ILogger logger)
    {
        var segments = context.Request.Path.Value?.Split('/');
        var description = segments is ["", "movie", _, _, _, "poster" or "backdrop"] ? "movie artwork" : ProxyRequestDescriptor.Describe(context.Request);

        return LogAsync(context, next, playlist, description, false, logger);
    }

    private static async Task LogAsync(HttpContext context, RequestDelegate next, string playlist, string description, bool requiresUpstream, ILogger logger)
    {
        var method = SingleLine(context.Request.Method);
        description = SingleLine(description);
        playlist = SingleLine(playlist);
        var details = ClientDetails.FromRequest(context);
        var client = details with { UserAgent = SingleLine(JsonSerializer.Serialize(details.UserAgent)) };
        var stopwatch = Stopwatch.StartNew();

        var failed = false;
        logger.LogDebug("--> {Destination} {Method} {Description} source={Source} client_ip={ClientIp} user_agent={UserAgent}", GetDestination(requiresUpstream), method, description, playlist, client.IpAddress, client.UserAgent);

        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            failed = true;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            WriteCompletion(context, method, description, playlist, client, requiresUpstream && context.Items.ContainsKey(LocalResponseKey) is false, stopwatch.ElapsedMilliseconds, failed, logger);
        }
    }

    private static void WriteCompletion(HttpContext context, string method, string description, string playlist, ClientDetails client, bool requiresUpstream, long elapsedMilliseconds, bool failed, ILogger logger)
    {
        var fileDetails = GetFileDetails(context);
        var level = failed ? LogLevel.Error : context.Response.StatusCode switch
        {
            >= 500 => LogLevel.Error,
            >= 400 => LogLevel.Warning,
            _ when context.RequestAborted.IsCancellationRequested => LogLevel.Debug,
            _ => LogLevel.Information
        };
        var outcome = failed ? "failed" : context.RequestAborted.IsCancellationRequested ? "aborted" : "completed";
        var failure = context.Items.TryGetValue(FailureKey, out var reason) ? SingleLine($" error_reason={reason}") : "";
        logger.Log(level, "<-- {Destination} {Method} {Description} source={Source} client_ip={ClientIp} user_agent={UserAgent}{FileDetails} status={StatusCode} outcome={Outcome} duration_ms={ElapsedMilliseconds}{Failure}", GetDestination(requiresUpstream), method, description, playlist, client.IpAddress, client.UserAgent, fileDetails, context.Response.StatusCode, outcome, elapsedMilliseconds, failure);
    }

    private static string GetFileDetails(HttpContext context)
    {
        if (context.Items.TryGetValue(FileSourceKey, out var value) is false || value is not FileSource fileSource)
        {
            return string.Empty;
        }

        var age = fileSource.Age is { } fileAge ? FormatAge(fileAge) : "missing";

        return $" file_source={fileSource.Source} file_age={age}";
    }

    public static string FormatAge(TimeSpan age)
    {
        var normalizedAge = age < TimeSpan.Zero ? TimeSpan.Zero : age;

        if (normalizedAge.TotalDays >= 1)
        {
            return $"{(int)normalizedAge.TotalDays}d{normalizedAge.Hours}h";
        }

        if (normalizedAge.TotalHours >= 1)
        {
            return $"{(int)normalizedAge.TotalHours}h{normalizedAge.Minutes}m";
        }

        if (normalizedAge.TotalMinutes >= 1)
        {
            return $"{(int)normalizedAge.TotalMinutes}m{normalizedAge.Seconds}s";
        }

        return $"{(int)normalizedAge.TotalSeconds}s";
    }

    private static string GetDestination(bool requiresUpstream) => requiresUpstream ? "UPSTREAM" : "LOCAL";

    private sealed record FileSource(string Source, TimeSpan? Age);
}
