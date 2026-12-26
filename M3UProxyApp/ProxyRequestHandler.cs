using System.Net.Http.Headers;
using System.Text;
using DotNetLab.M3UProxy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp;

internal sealed class ProxyRequestHandler(IReadOnlyList<ProxySource> sources, Uri publicBaseUri, bool serveDownloadedFiles, ChromeContentClient chromeClient, DownloadRefreshCoordinator downloadRefresh, ProxyTraffic traffic, IReadOnlyDictionary<ProxySource, MetadataRequests> metadata, LogRedactor redactor, ILogger? logger = null)
{
    private static readonly string[] ForwardedResponseHeaders = ["accept-ranges", "cache-control", "content-disposition", "content-range", "content-type", "etag", "last-modified", "retry-after"];

    public async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.ContentSecurityPolicy = "sandbox; frame-ancestors 'none'";
        var source = ProxySourceResolver.Resolve(context.Request, sources);

        if (source is null)
        {
            ProxyRequestLogger.SetFailure(context, "unknown_credentials");
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Unknown username or password.", context.RequestAborted);

            return;
        }

        try
        {
            await RouteAsync(context, source);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "Proxy request failed source={Source} request={Description}", ProxyRequestLogger.SingleLine(source.Name), ProxyRequestLogger.SingleLine(ProxyRequestDescriptor.Describe(context.Request)));
            await WriteErrorAsync(context, exception);
        }
    }

    private async Task RouteAsync(HttpContext context, ProxySource source)
    {
        var path = context.Request.Path.Value ?? "/";
        var upstreamUri = UpstreamRequestFactory.CreateUri(context.Request, source, path);

        if (path.Equals("/get.php", StringComparison.OrdinalIgnoreCase))
        {
            await WritePlaylistAsync(context, source, upstreamUri);

            return;
        }

        if (path.Equals("/xmltv.php", StringComparison.OrdinalIgnoreCase))
        {
            await WriteEpgAsync(context, source, upstreamUri);

            return;
        }

        if (path.Equals("/player_api.php", StringComparison.OrdinalIgnoreCase))
        {
            if (metadata[source].TryGetAsync(context.Request, upstreamUri, context.RequestAborted) is { } reply)
            {
                await WriteMetadataAsync(context, await reply);

                return;
            }

            await ProxyTextAsync(context, upstreamUri, source, false, string.IsNullOrWhiteSpace(context.Request.Query["action"]));

            return;
        }

        await ProxyStreamAsync(context, source, upstreamUri);
    }

    private static async Task WriteMetadataAsync(HttpContext context, MetadataReply reply)
    {
        if (reply.Local)
        {
            ProxyRequestLogger.SetLocalResponse(context);
        }

        if (reply.CacheHit)
        {
            ProxyTraffic.MarkCacheHit(context);
        }

        context.Response.StatusCode = reply.Status;
        context.Response.ContentType = reply.ContentType;

        if (reply.RetryAfter is not null)
        {
            context.Response.Headers.RetryAfter = reply.RetryAfter;
        }

        if (HttpMethods.IsHead(context.Request.Method) is false)
        {
            await context.Response.WriteAsync(reply.Content, Encoding.UTF8, context.RequestAborted);
        }
    }

    private async Task WritePlaylistAsync(HttpContext context, ProxySource source, Uri upstreamUri)
    {
        var transferBody = HttpMethods.IsGet(context.Request.Method);

        if (serveDownloadedFiles)
        {
            var refreshed = false;

            if (transferBody)
            {
                refreshed = await downloadRefresh.UpdateIfStaleAsync(source.Playlist, context.RequestAborted);
                ProxyRequestLogger.SetFileSource(context, source.Playlist.FilePath, refreshed);
            }

            if (refreshed is false)
            {
                ProxyTraffic.MarkCacheHit(context);
            }

            using var cached = transferBody ? traffic.TrackFile(source.Name, "M3U", "cache", GetClient(context)) : null;
            await LocalContentResponseWriter.WritePlaylistAsync(context, source, publicBaseUri);
            cached?.Complete();

            return;
        }

        using var upstream = transferBody ? traffic.TrackFile(source.Name, "M3U", "upstream", GetClient(context)) : null;
        await ProxyTextAsync(context, upstreamUri, source, true, false, upstream);

        if (context.Response.StatusCode is >= 200 and < 300)
        {
            upstream?.Complete();
        }
    }

    private async Task WriteEpgAsync(HttpContext context, ProxySource source, Uri upstreamUri)
    {
        var transferBody = HttpMethods.IsGet(context.Request.Method);

        if (serveDownloadedFiles)
        {
            var refreshed = false;

            if (transferBody && source.Epg is not null)
            {
                refreshed = await downloadRefresh.UpdateIfStaleAsync(source.Epg, context.RequestAborted);
                ProxyRequestLogger.SetFileSource(context, source.Epg.FilePath, refreshed);
            }

            if (refreshed is false && source.Epg is not null)
            {
                ProxyTraffic.MarkCacheHit(context);
            }

            using var cached = transferBody && source.Epg is not null ? traffic.TrackFile(source.Name, "EPG", "cache", GetClient(context)) : null;
            await LocalContentResponseWriter.WriteEpgAsync(context, source);
            cached?.Complete();

            return;
        }

        using var upstream = transferBody ? traffic.TrackFile(source.Name, "EPG", "upstream", GetClient(context)) : null;
        await ProxyStreamAsync(context, source, upstreamUri, upstream);

        if (context.Response.StatusCode is >= 200 and < 300)
        {
            upstream?.Complete();
        }
    }

    private async Task ProxyTextAsync(HttpContext context, Uri upstreamUri, ProxySource source, bool rewriteM3U, bool rewriteLogin, IProgress<DownloadProgress>? progress = null)
    {
        await using var upstreamResponse = await chromeClient.OpenAsync(upstreamUri, source.Servers, UpstreamRequestFactory.CreateHeaders(context.Request), context.RequestAborted);
        var bytes = await upstreamResponse.ReadAllBytesAsync(context.RequestAborted, progress);
        var content = M3UContentRewriter.Rewrite(Encoding.UTF8.GetString(bytes), source.ServerUrls, publicBaseUri);

        if (rewriteLogin && upstreamResponse.StatusCode is >= 200 and < 300)
        {
            content = XtreamResponseRewriter.RewriteLogin(content, publicBaseUri);
        }

        context.Response.StatusCode = upstreamResponse.StatusCode;
        context.Response.ContentType = rewriteM3U ? "application/x-mpegURL; charset=utf-8" : GetContentType(upstreamResponse);

        if (upstreamResponse.Headers.TryGetValue("retry-after", out var retryAfter))
        {
            context.Response.Headers.RetryAfter = retryAfter;
        }

        if (HttpMethods.IsHead(context.Request.Method) is false)
        {
            await context.Response.WriteAsync(content, Encoding.UTF8, context.RequestAborted);
        }
    }

    private async Task ProxyStreamAsync(HttpContext context, ProxySource source, Uri upstreamUri, IProgress<DownloadProgress>? progress = null)
    {
        await using var upstreamResponse = await chromeClient.OpenAsync(upstreamUri, source.Servers, UpstreamRequestFactory.CreateHeaders(context.Request), context.RequestAborted);
        context.Response.StatusCode = upstreamResponse.StatusCode;
        CopyResponseHeaders(upstreamResponse, context.Response);

        if (HttpMethods.IsHead(context.Request.Method) is false)
        {
            if (source.Servers is not null && upstreamResponse.StatusCode is 200 && IsHlsPlaylist(upstreamUri, upstreamResponse))
            {
                var bytes = await upstreamResponse.ReadAllBytesAsync(context.RequestAborted);
                var playlist = M3UContentRewriter.Rewrite(Encoding.UTF8.GetString(bytes), source.ServerUrls, publicBaseUri);
                context.Response.ContentLength = null;
                context.Response.Headers.Remove("etag");
                await context.Response.WriteAsync(playlist, Encoding.UTF8, context.RequestAborted);

                return;
            }

            using var stream = upstreamResponse.StatusCode is >= 200 and < 300 && StreamIdentity.FromPath(upstreamUri.AbsolutePath, source) is { } identity
                ? traffic.TrackStream(source, identity, GetClient(context), IsAttachment(upstreamResponse))
                : null;
            var transferProgress = stream is { TracksTransfer: true } ? stream : progress;

            if (upstreamResponse.StatusCode is >= 200 and < 300 && IsHlsPlaylist(upstreamUri, upstreamResponse) is false && (stream is not null || IsMedia(upstreamUri, upstreamResponse)))
            {
                await traffic.TrackMediaAsync(context, () => upstreamResponse.CopyToAsync(context.Response.Body, context.RequestAborted, transferProgress));
            }
            else
            {
                await upstreamResponse.CopyToAsync(context.Response.Body, context.RequestAborted, transferProgress);
            }
        }
    }

    private static bool IsHlsPlaylist(Uri uri, ChromeContentResponse response) =>
        uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || GetContentType(response).Contains("mpegurl", StringComparison.OrdinalIgnoreCase);

    private static bool IsMedia(Uri uri, ChromeContentResponse response)
    {
        var type = GetContentType(response);

        return type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAttachment(ChromeContentResponse response) =>
        response.Headers.TryGetValue("content-disposition", out var header) && ContentDispositionHeaderValue.TryParse(header, out var disposition)
        && disposition.DispositionType.Equals("attachment", StringComparison.OrdinalIgnoreCase);

    private ClientDetails GetClient(HttpContext context)
    {
        var client = ClientDetails.FromRequest(context);

        return client with { UserAgent = redactor.Redact(client.UserAgent) };
    }

    private static void CopyResponseHeaders(ChromeContentResponse upstreamResponse, HttpResponse response)
    {
        foreach (var headerName in ForwardedResponseHeaders)
        {
            if (upstreamResponse.Headers.TryGetValue(headerName, out var value))
            {
                response.Headers[headerName] = value;
            }
        }

        if (upstreamResponse.Headers.TryGetValue("content-length", out var contentLength) && long.TryParse(contentLength, out var length))
        {
            response.ContentLength = length;
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, Exception exception)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();

            return;
        }

        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        ProxyRequestLogger.SetFailure(context, exception switch
        {
            FileNotFoundException or DirectoryNotFoundException => "missing_file",
            UnauthorizedAccessException => "file_access_denied",
            TimeoutException => "timeout",
            _ => "proxy_exception"
        });
        await context.Response.WriteAsync($"Upstream request failed: {exception.Message}", context.RequestAborted);
    }

    private static string GetContentType(ChromeContentResponse response) => response.Headers.TryGetValue("content-type", out var contentType) ? contentType : "application/json; charset=utf-8";
}
