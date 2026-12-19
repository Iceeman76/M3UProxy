using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp.LocalVod;

internal sealed record VodCatalog(MovieFile[] Movies, int NextId = 1);

internal sealed class VodLibrary(LocalMoviePlaylist playlist, string catalogPath, VodMetadataClient metadata, TimeProvider time, ILogger<VodLibrary> logger) : BackgroundService
{
    private readonly string root = playlist.MovieFolder;
    private volatile VodCatalog catalog = new([]);
    private volatile IReadOnlyDictionary<int, MovieFile> moviesById = new Dictionary<int, MovieFile>();
    public VodArtworkCache Artwork { get; } = new(Path.ChangeExtension(catalogPath, ".artwork"));
    public MovieFile[] Movies => catalog.Movies;
    public MovieFile? GetMovie(int id) => moviesById.GetValueOrDefault(id);

    public static string CatalogPath(string directory, LocalMoviePlaylist playlist)
    {
        var root = OperatingSystem.IsWindows() ? playlist.MovieFolder.ToUpperInvariant() : playlist.MovieFolder;
        return Path.Combine(directory, "local-vod", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root))).ToLowerInvariant() + ".json");
    }

    public void Load(string? legacyPath = null)
    {
        var source = File.Exists(catalogPath) ? catalogPath : legacyPath;

        if (source is null || File.Exists(source) is false)
        {
            return;
        }

        using var stream = File.OpenRead(source);
        var stored = JsonSerializer.Deserialize<VodCatalog>(stream) ?? throw new InvalidDataException("Local VOD catalog is empty.");
        var movies = stored.Movies.Where(movie => VodFiles.Paths.Equals(root, movie.Root) && VodFiles.IsBelow(root, movie.Path)).ToArray();
        Publish(stored with { Movies = movies });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), time);

        do
        {
            await ScanAsync(stoppingToken);
        }
        while (stoppingToken.IsCancellationRequested is false && await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task ScanAsync(CancellationToken cancellationToken)
    {
        var issues = new List<string>();
        var movies = new List<MovieFile>();
        var nextId = catalog.NextId;
        var previous = Movies.ToDictionary(movie => movie.Path, VodFiles.Paths);

        try
        {
            if (VodFiles.Attributes(root) is not { } attributes || attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException("Folder is unavailable or is a link.");
            }

            ScanFolder(root, previous, movies, issues, ref nextId, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Movie folder unavailable playlist={Playlist} folder={Folder} reason={Reason}; previous entries kept", playlist.Name, root, exception.Message);

            return;
        }

        try
        {
            PreserveRenamedIds(previous, movies);
            Save(catalog with { Movies = movies.ToArray(), NextId = nextId });
            Artwork.Refresh(Movies, issues, cancellationToken);
            await RefreshMetadataAsync(issues, cancellationToken);
            var unmatched = Movies.Where(movie => movie.NeedsMatch).OrderBy(movie => movie.Path, VodFiles.Paths).ToArray();
            var report = Path.ChangeExtension(catalogPath, ".report.txt");
            var lines = new List<string> { playlist.Name, root, $"Movies: {Movies.Length} | Need metadata: {unmatched.Length} | Scan issues: {issues.Count}" };
            lines.AddRange(issues);
            lines.AddRange(unmatched.Select(movie => $"Needs metadata: {Path.GetRelativePath(root, movie.Path)}"));
            File.WriteAllLines(report, lines);
            logger.LogInformation("Local movie scan completed playlist={Playlist} movies={Movies} needs_metadata={Unmatched} issues={Issues} report={Report}", playlist.Name, Movies.Length, unmatched.Length, issues.Count, report);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not save local movie catalog playlist={Playlist}", playlist.Name);
        }
    }

    private void ScanFolder(string directory, Dictionary<string, MovieFile> previous, List<MovieFile> movies, List<string> issues, ref int nextId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().OrderBy(entry => entry.Name, VodFiles.Paths).ToArray();
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<string>();
        var videos = new List<FileInfo>();
        var discImages = new List<string>();
        var archives = new List<string>();

        foreach (var entry in entries)
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                issues.Add($"Link skipped: {Path.GetRelativePath(root, entry.FullName)}");
            }
            else if (entry is DirectoryInfo)
            {
                folders.Add(entry.FullName);
            }
            else if (entry is FileInfo file)
            {
                files.TryAdd(file.Name, file.FullName);

                if (VodFiles.IsVideo(file.FullName))
                {
                    videos.Add(file);
                }
                else if (VodFiles.IsDiscImage(file.Extension))
                {
                    discImages.Add(file.Name);
                }
                else if (VodFiles.IsArchive(file.Extension))
                {
                    archives.Add(file.Name);
                }
            }
        }

        foreach (var entry in videos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = entry.FullName;
            var stem = Path.GetFileNameWithoutExtension(path);
            var dedicatedFolder = videos.Count == 1 && VodFiles.IsBelow(root, directory);
            previous.TryGetValue(path, out var existing);
            var local = VodFiles.FromName(stem);
            MovieMetadata? alternate = null;

            if (dedicatedFolder)
            {
                var folderMetadata = VodFiles.FromName(Path.GetFileName(directory));
                var preferFolder = VodFiles.IsGenericTitle(local.Title) || folderMetadata.Year is not null && (local.Year is null || VodFiles.HasReleaseTag(stem));
                alternate = preferFolder ? local : folderMetadata;
                local = preferFolder ? folderMetadata : local;

                if (alternate.Title.Equals(local.Title, StringComparison.OrdinalIgnoreCase) && alternate.Year == local.Year || VodFiles.IsGenericTitle(alternate.Title))
                {
                    alternate = null;
                }
            }

            string?[] metadataNames = [stem + ".nfo", dedicatedFolder ? "movie.nfo" : null, stem + ".xml", dedicatedFolder ? "movie.xml" : null];

            foreach (var name in metadataNames.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (files.TryGetValue(name, out var sidecar) is false)
                {
                    continue;
                }

                try
                {
                    if (VodFiles.ReadMetadata(sidecar, local) is { } details)
                    {
                        local = details;
                        alternate = null;
                        break;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
                {
                    issues.Add($"Metadata could not be read: {Path.GetRelativePath(root, sidecar)}");
                }
            }

            var sameMatch = existing is not null && existing.Local.Title == local.Title && existing.Local.Year == local.Year &&
                existing.Local.TmdbId == local.TmdbId && existing.Local.ImdbId == local.ImdbId &&
                existing.AlternateTitle == alternate?.Title && existing.AlternateYear == alternate?.Year;
            var online = sameMatch ? existing!.Online : null;
            movies.Add(new MovieFile(existing?.Id ?? nextId++, root, path, local, online, sameMatch ? existing!.CheckedAt : null,
                NeedsMatch: online is null && local.HasDetails is false,
                LocalPoster: FindImage(files, stem + "-poster", dedicatedFolder ? "poster" : null, dedicatedFolder ? "folder" : null),
                LocalBackdrop: FindImage(files, stem + "-fanart", dedicatedFolder ? "fanart" : null, dedicatedFolder ? "backdrop" : null),
                Length: entry.Length, WriteTimeUtc: entry.LastWriteTimeUtc, AlternateTitle: alternate?.Title, AlternateYear: alternate?.Year));
        }

        var directVideoCount = movies.Count;

        foreach (var folder in folders)
        {
            ScanFolder(folder, previous, movies, issues, ref nextId, cancellationToken);
        }

        var checkArchives = archives.Count > 0 && Path.GetFileName(directory).ToLowerInvariant() is not ("subs" or "subtitles");

        if (videos.Count == 0 && movies.Count == directVideoCount && (checkArchives || discImages.Count > 0) && VodFiles.IsBelow(root, directory))
        {
            var reason = discImages.Count > 0 ? $"Disc image requires a playable video file: {string.Join(", ", discImages)}" : $"Archive requires extraction: {string.Join(", ", archives)}";
            issues.Add($"{Path.GetRelativePath(root, directory)} — {reason}");
        }
    }

    private static void PreserveRenamedIds(Dictionary<string, MovieFile> previous, List<MovieFile> movies)
    {
        var currentPaths = movies.Select(movie => movie.Path).ToHashSet(VodFiles.Paths);
        var missing = previous.Values.Where(movie => movie.Length is not null && currentPaths.Contains(movie.Path) is false)
            .ToLookup(movie => (movie.Length, movie.WriteTimeUtc));
        var added = movies.Select((movie, index) => (Movie: movie, Index: index)).Where(entry => previous.ContainsKey(entry.Movie.Path) is false)
            .GroupBy(entry => (entry.Movie.Length, entry.Movie.WriteTimeUtc));

        foreach (var group in added)
        {
            var previousMatches = missing[group.Key].Take(2).ToArray();

            if (previousMatches is [var match] && group.Take(2).ToArray() is [var entry])
            {
                movies[entry.Index] = entry.Movie with { Id = match.Id };
            }
        }
    }

    private async Task RefreshMetadataAsync(List<string> issues, CancellationToken cancellationToken)
    {
        if (metadata.Enabled is false)
        {
            return;
        }

        var now = time.GetUtcNow();
        var movies = Movies.ToArray();
        var changes = 0;

        for (var index = 0; index < movies.Length; index++)
        {
            var movie = movies[index];

            if (movie.CheckedAt is { } checkedAt && now - checkedAt < TimeSpan.FromDays(7))
            {
                continue;
            }

            try
            {
                var tmdbId = movie.Local.TmdbId ?? movie.Online?.TmdbId;

                if (tmdbId is null && movie.Local.ImdbId is { } imdbId)
                {
                    tmdbId = await metadata.FindMovieIdAsync(imdbId, cancellationToken);
                }

                tmdbId ??= VodMetadataClient.SelectMatch(movie.Local, await metadata.SearchAsync(movie.Local.Title, movie.Local.Year, cancellationToken));

                if (tmdbId is null && movie.AlternateTitle is { } alternateTitle)
                {
                    var alternate = new MovieMetadata(alternateTitle, movie.AlternateYear);
                    tmdbId = VodMetadataClient.SelectMatch(alternate, await metadata.SearchAsync(alternate.Title, alternate.Year, cancellationToken));
                }

                var online = tmdbId is { } id ? await metadata.GetAsync(id, cancellationToken) : null;
                movies[index] = movie with { Online = online ?? movie.Online, CheckedAt = now, NeedsMatch = online is null && movie.Online is null && movie.Local.HasDetails is false };
                changes++;

                if (changes % 20 == 0)
                {
                    Save(catalog with { Movies = movies.ToArray() });
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException || exception is OperationCanceledException && cancellationToken.IsCancellationRequested is false)
            {
                issues.Add("TMDB did not respond successfully. Previously fetched metadata was kept.");
                logger.LogWarning("Local movie metadata refresh failed playlist={Playlist} reason={Reason}", playlist.Name, exception.GetType().Name);
                break;
            }
        }

        if (changes > 0)
        {
            Save(catalog with { Movies = movies });
        }
    }

    private static string? FindImage(Dictionary<string, string> files, params string?[] stems) => stems.OfType<string>()
        .SelectMany(stem => new[] { ".jpg", ".jpeg", ".png", ".webp" }.Select(extension => files.GetValueOrDefault(stem + extension))).FirstOrDefault(path => path is not null);

    private void Publish(VodCatalog value)
    {
        moviesById = value.Movies.ToDictionary(movie => movie.Id);
        catalog = value;
    }

    private void Save(VodCatalog value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(catalogPath)!);
        var temporary = catalogPath + ".tmp";

        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, catalogPath, overwrite: true);
        Publish(value);
    }
}
