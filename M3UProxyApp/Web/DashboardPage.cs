using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp.Web;

internal static class DashboardPage
{
    public static string LoadContent()
    {
        using var stream = OpenResource("M3UProxy.Web.Dashboard");
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }

    public static void MapEndpoints(WebApplication application, IReadOnlyList<ProxySource> sources, ProxyOptions options, DownloadRefreshCoordinator refresh, ProxyTraffic traffic, IReadOnlyCollection<MetadataRequests> vodInfo)
    {
        var titles = new PlaylistTitleIndex();
        application.MapGet("/_dashboard/dashboard.js", () => Results.Stream(OpenResource("M3UProxy.Web.Dashboard.Script"), "text/javascript; charset=utf-8"));
        application.MapGet("/_dashboard/status", (Func<HttpContext, Task<IResult>>)(async context =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var now = DateTimeOffset.UtcNow;
            var maxAge = TimeSpan.FromMinutes(options.DownloadMaxAgeMinutes);
            var playlists = sources.Select(source => new PlaylistStatus(source.Name, GetFileStatus(source.Playlist, now, maxAge), source.Epg is { } guide ? GetFileStatus(guide, now, maxAge) : null)).ToArray();
            var streams = await DescribeStreamsAsync(traffic.GetActiveStreams(), titles, context.RequestAborted);

            return Results.Json(new DashboardStatus(traffic.GetSnapshot(now), playlists, streams, traffic.GetFileTransfers(), refresh.IsRefreshing, options.ServeDownloadedFiles, vodInfo.Select(requests => requests.GetStatus()).ToArray()));
        }));
    }

    private static async Task<IReadOnlyList<StreamStatus>> DescribeStreamsAsync(IReadOnlyList<ActiveStream> active, PlaylistTitleIndex index, CancellationToken cancellationToken)
    {
        var titlesBySource = new Dictionary<ProxySource, IReadOnlyDictionary<StreamIdentity, string>>();
        var streams = new List<StreamStatus>(active.Count);

        foreach (var stream in active)
        {
            if (titlesBySource.TryGetValue(stream.Source, out var titles) is false)
            {
                titles = await index.GetTitlesAsync(stream.Source, cancellationToken);
                titlesBySource.Add(stream.Source, titles);
            }

            var identity = stream.Identity;
            var title = titles.GetValueOrDefault(identity);

            if (title is null && identity.Kind is "Catch-up")
            {
                title = titles.GetValueOrDefault(identity with { Kind = "Live" });
            }

            var number = identity.Id.Length <= 24 && identity.Id.All(char.IsAsciiDigit) ? identity.Id : null;
            streams.Add(new StreamStatus(stream.Source.Name, identity.Kind, title, number, stream.Client, (long)Stopwatch.GetElapsedTime(stream.Started).TotalSeconds));
        }

        return streams;
    }

    private static FileStatus GetFileStatus(DownloadJob job, DateTimeOffset now, TimeSpan maxAge)
    {
        var file = new FileInfo(job.FilePath);

        if (file.Exists is false)
        {
            return new FileStatus("missing", null);
        }

        var updated = file.LastWriteTimeUtc;

        return new FileStatus(now - updated >= maxAge ? "stale" : "fresh", updated) { SizeBytes = file.Length };
    }

    private static Stream OpenResource(string name) => typeof(DashboardPage).Assembly.GetManifestResourceStream(name)!;

    private sealed record DashboardStatus(TrafficSnapshot Traffic, IReadOnlyList<PlaylistStatus> Playlists, IReadOnlyList<StreamStatus> ActiveStreams, IReadOnlyList<FileTransferStatus> FileTransfers, bool Refreshing, bool ServeDownloadedFiles, IReadOnlyList<VodInfoStatus> VodInfo);

    private sealed record StreamStatus(string Playlist, string Kind, string? Title, string? Id, ClientDetails Client, long ElapsedSeconds);

    private sealed record PlaylistStatus(string Name, FileStatus M3u, FileStatus? Epg);

    private sealed record FileStatus(string State, DateTime? Updated)
    {
        public long? SizeBytes { get; init; }
    }
}
