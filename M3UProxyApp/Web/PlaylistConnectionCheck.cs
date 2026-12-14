using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using DotNetLab.M3UProxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class PlaylistConnectionCheck(ChromeContentClient chromeClient, ILogger<PlaylistConnectionCheck> logger)
{
    private const int MaximumResponseBytes = 64 * 1024;
    private readonly ConcurrentDictionary<(ProxySource Source, int Index), ServerCheckStatus> checks = new();
    private int running;

    public ServerCheckStatus? GetStatus(ProxySource source, int index) => checks.GetValueOrDefault((source, index));

    public async Task<IResult> RunAsync(ProxySource source, CancellationToken cancellationToken, int? serverIndex = null)
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) is not 0)
        {
            return Results.Text("A connection check is already running. Try again shortly.", statusCode: StatusCodes.Status429TooManyRequests);
        }

        var started = Stopwatch.GetTimestamp();

        try
        {
            var index = serverIndex ?? 0;
            var origin = source.ServerUrls[index];
            var result = await CheckLoginAsync(UpstreamRequestFactory.CreateXtreamLoginUri(source, origin), cancellationToken);
            var status = new ServerCheckStatus(result.StatusCode is StatusCodes.Status200OK, result.Message, result.UpstreamStatus, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, DateTimeOffset.UtcNow);
            checks[(source, index)] = status;
            var level = result.StatusCode is StatusCodes.Status200OK ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level, "<-- UPSTREAM GET Xtream login source={Source} origin=settings status={Status} upstream_status={UpstreamStatus} result={Result} duration_ms={ElapsedMilliseconds} server={Server}", source.Name, result.StatusCode, result.UpstreamStatus, result.Message, status.ElapsedMilliseconds, origin.GetLeftPart(UriPartial.Authority));

            return serverIndex is null ? Results.Text(result.Message, statusCode: result.StatusCode) : Results.Json(status);
        }
        finally
        {
            Volatile.Write(ref running, 0);
        }
    }

    private async Task<CheckResult> CheckLoginAsync(Uri loginUri, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        int? upstreamStatus = null;

        try
        {
            await using var response = await chromeClient.OpenAsync(loginUri.AbsoluteUri, cancellationToken: timeout.Token);
            upstreamStatus = response.StatusCode;

            if (response.StatusCode is 401 or 403)
            {
                return new CheckResult(StatusCodes.Status401Unauthorized, upstreamStatus, "The Xtream server rejected the login.");
            }

            if (response.StatusCode is < 200 or >= 300)
            {
                return new CheckResult(StatusCodes.Status502BadGateway, upstreamStatus, $"The Xtream server returned HTTP {response.StatusCode}.");
            }

            return await ReadLoginAsync(response, timeout.Token);
        }
        catch (JsonException)
        {
            return new CheckResult(StatusCodes.Status502BadGateway, upstreamStatus, "The server did not return a valid Xtream login response.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested is false)
        {
            return new CheckResult(StatusCodes.Status504GatewayTimeout, upstreamStatus, "The Xtream login timed out.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new CheckResult(StatusCodes.Status502BadGateway, upstreamStatus, "Could not reach the Xtream server. Check the server address and browser settings.");
        }
    }

    private static async Task<CheckResult> ReadLoginAsync(ChromeContentResponse response, CancellationToken cancellationToken)
    {
        using var content = new MemoryStream();

        while (true)
        {
            var chunk = await response.ReadChunkAsync(cancellationToken);

            if (chunk.Length is 0)
            {
                break;
            }

            if (content.Length + chunk.Length > MaximumResponseBytes)
            {
                return new CheckResult(StatusCodes.Status502BadGateway, response.StatusCode, "The Xtream login response was larger than expected.");
            }

            content.Write(chunk);
        }

        var json = content.GetBuffer().AsMemory(0, (int)content.Length);

        if (json.Span.StartsWith("\uFEFF"u8))
        {
            json = json[3..];
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.ValueKind is not JsonValueKind.Object || root.TryGetProperty("user_info", out var userInfo) is false || userInfo.ValueKind is not JsonValueKind.Object || userInfo.TryGetProperty("auth", out var auth) is false)
        {
            return new CheckResult(StatusCodes.Status502BadGateway, response.StatusCode, "The server did not return a valid Xtream login response.");
        }

        var authenticated = auth.ValueKind switch
        {
            JsonValueKind.Number => auth.TryGetInt32(out var value) && value is 1,
            JsonValueKind.String => auth.GetString() is "1",
            JsonValueKind.True => true,
            _ => false
        };

        return authenticated
            ? new CheckResult(StatusCodes.Status200OK, response.StatusCode, "Connection verified. Xtream login succeeded.")
            : new CheckResult(StatusCodes.Status401Unauthorized, response.StatusCode, "The Xtream server rejected the login.");
    }

    private sealed record CheckResult(int StatusCode, int? UpstreamStatus, string Message);
}

internal sealed record ServerCheckStatus(bool Online, string Message, int? UpstreamStatus, long ElapsedMilliseconds, DateTimeOffset CheckedAt);
