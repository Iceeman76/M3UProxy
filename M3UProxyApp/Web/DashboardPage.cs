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

    public static void MapEndpoints(WebApplication application, IReadOnlyList<ProxySource> sources, ProxyOptions options, DownloadRefreshCoordinator refresh, ProxyTraffic traffic)
    {
        application.MapGet("/_dashboard/dashboard.js", () => Results.Stream(OpenResource("M3UProxy.Web.Dashboard.Script"), "text/javascript; charset=utf-8"));
        application.MapGet("/_dashboard/status", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var now = DateTimeOffset.UtcNow;
            var maxAge = TimeSpan.FromMinutes(options.DownloadMaxAgeMinutes);
            var playlists = sources.Select(source => new PlaylistStatus(source.Name, GetFileStatus(source.Playlist, now, maxAge), source.Epg is { } guide ? GetFileStatus(guide, now, maxAge) : null)).ToArray();

            return Results.Json(new DashboardStatus(traffic.GetSnapshot(now), playlists, refresh.IsRefreshing, options.ServeDownloadedFiles));
        });
    }

    private static FileStatus GetFileStatus(DownloadJob job, DateTimeOffset now, TimeSpan maxAge)
    {
        var file = new FileInfo(job.FilePath);

        if (file.Exists is false)
        {
            return new FileStatus("missing", null);
        }

        var updated = file.LastWriteTimeUtc;

        return new FileStatus(now - updated >= maxAge ? "stale" : "fresh", updated);
    }

    private static Stream OpenResource(string name) => typeof(DashboardPage).Assembly.GetManifestResourceStream(name)!;

    private sealed record DashboardStatus(TrafficSnapshot Traffic, IReadOnlyList<PlaylistStatus> Playlists, bool Refreshing, bool ServeDownloadedFiles);

    private sealed record PlaylistStatus(string Name, FileStatus M3u, FileStatus? Epg);

    private sealed record FileStatus(string State, DateTime? Updated);
}
