using System.Diagnostics;
using System.Globalization;
using DotNetLab.M3UProxy;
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

    public static void MapEndpoints(WebApplication application, IReadOnlyList<ProxySource> sources, ProxyOptions options, DownloadRefreshCoordinator refresh, ProxyTraffic traffic, MetadataCache metadata, IReadOnlyCollection<MetadataRequests> vodInfo)
    {
        var titles = new LocalFileIndex<IReadOnlyDictionary<StreamIdentity, PlaylistStream>>(PlaylistTitleIndex.ReadAsync, application.Lifetime.ApplicationStopping);
        var guide = new LocalFileIndex<XmltvProgrammeIndex>(XmltvProgrammeIndex.ReadAsync, application.Lifetime.ApplicationStopping);
        application.MapGet("/_dashboard/dashboard.js", () => Results.Stream(OpenResource("M3UProxy.Web.Dashboard.Script"), "text/javascript; charset=utf-8"));
        application.MapGet("/_dashboard/status", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var now = DateTimeOffset.UtcNow;
            var maxAge = TimeSpan.FromMinutes(options.DownloadMaxAgeMinutes);
            var playlists = sources.Select(source => new PlaylistStatus(source.Name, GetFileStatus(source.Playlist, now, maxAge), source.Epg is { } epg ? GetFileStatus(epg, now, maxAge) : null)).ToArray();
            var streams = DescribeStreams(traffic.GetActiveStreams(), titles, guide, metadata, now).Concat(traffic.GetLocalMovies().Select(DescribeLocalMovie)).ToArray();

            return Results.Json(new DashboardStatus(traffic.GetSnapshot(now), traffic.GetMediaBytesPerSecond(), playlists, streams, traffic.GetFileTransfers(), refresh.IsRefreshing, options.ServeDownloadedFiles, vodInfo.Select(requests => requests.GetStatus()).ToArray()));
        });
    }

    private static StreamStatus DescribeLocalMovie(LocalMovieStatus movie) => new(movie.Playlist, "Movie", movie.Title,
        movie.WaitingForRequest ? "Waiting for the next request" : "Serving local video", null, null, null,
        movie.MovieId.ToString(CultureInfo.InvariantCulture), movie.Client, movie.ElapsedSeconds, false, false, null);

    private static IReadOnlyList<StreamStatus> DescribeStreams(IReadOnlyList<ActiveStream> active, LocalFileIndex<IReadOnlyDictionary<StreamIdentity, PlaylistStream>> titles, LocalFileIndex<XmltvProgrammeIndex> guide, MetadataCache metadata, DateTimeOffset now)
    {
        var titlesBySource = new Dictionary<ProxySource, IReadOnlyDictionary<StreamIdentity, PlaylistStream>?>();
        var guidesBySource = new Dictionary<ProxySource, XmltvProgrammeIndex?>();
        var streams = new List<StreamStatus>(active.Count);

        foreach (var stream in active)
        {
            var source = stream.Source;
            var identity = stream.Identity;
            var label = metadata.GetStreamLabel(source, identity);
            PlaylistStream? local = null;
            GuideProgramme? programme = null;
            string? guideLogo = null;

            if (label?.Title is null || (identity.Kind is "Movie" or "Series" && label.ArtworkUrl is null))
            {
                if (titlesBySource.TryGetValue(source, out var playlist) is false)
                {
                    playlist = titles.Get(source, source.Playlist.FilePath, now);
                    titlesBySource.Add(source, playlist);
                }

                var lookup = identity.Kind is "Catch-up" ? identity with { Kind = "Live" } : identity;
                local = playlist?.GetValueOrDefault(lookup);
            }

            if (identity.Kind is "Live" or "Catch-up" && local?.EpgId is { } epgId && source.Epg is { } epg)
            {
                if (guidesBySource.TryGetValue(source, out var programmes) is false)
                {
                    programmes = guide.Get(source, epg.FilePath, now);
                    guidesBySource.Add(source, programmes);
                }

                guideLogo = programmes?.GetLogo(epgId);
                programme = identity.Kind is "Live" ? programmes?.GetCurrent(epgId, now) : null;
            }

            var number = identity.Id.Length <= 24 && identity.Id.All(char.IsAsciiDigit) ? identity.Id : null;
            var image = label?.ArtworkUrl ?? local?.LogoUrl;
            streams.Add(new StreamStatus(source.Name, identity.Kind, label?.Title ?? local?.Title, label?.Detail, programme, image, guideLogo == image ? null : guideLogo, number, stream.Client, (long)Stopwatch.GetElapsedTime(stream.Started).TotalSeconds, stream.IsDownload, stream.TracksTransfer, stream.Progress));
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

    private sealed record DashboardStatus(TrafficSnapshot Traffic, long[] MediaBytesPerSecond, IReadOnlyList<PlaylistStatus> Playlists, IReadOnlyList<StreamStatus> ActiveStreams, IReadOnlyList<FileTransferStatus> FileTransfers, bool Refreshing, bool ServeDownloadedFiles, IReadOnlyList<VodInfoStatus> VodInfo);

    private sealed record StreamStatus(string Playlist, string Kind, string? Title, string? Detail, GuideProgramme? Programme, string? LogoUrl, string? GuideLogoUrl, string? Id, ClientDetails Client, long ElapsedSeconds, bool IsDownload, bool TracksTransfer, DownloadProgress? Transfer);

    private sealed record PlaylistStatus(string Name, FileStatus M3u, FileStatus? Epg);

    private sealed record FileStatus(string State, DateTime? Updated)
    {
        public long? SizeBytes { get; init; }
    }
}
