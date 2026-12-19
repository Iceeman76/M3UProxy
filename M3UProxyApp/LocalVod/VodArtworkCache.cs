using System.Collections.Concurrent;

namespace DotNetLab.M3UProxyApp.LocalVod;

internal sealed class VodArtworkCache(string directory)
{
    private const long MaxImageBytes = 8 * 1024 * 1024;
    public string DirectoryPath { get; } = directory;

    public string? Find(int movieId, string original, string kind)
    {
        var path = EntryPath(movieId, original, kind);

        return File.Exists(path) ? path : null;
    }

    public void Refresh(IEnumerable<MovieFile> movies, List<string> issues, CancellationToken cancellationToken)
    {
        if (VodFiles.Attributes(DirectoryPath) is { } attributes && attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            issues.Add("Artwork cache folder is a link.");

            return;
        }

        var used = new ConcurrentDictionary<string, byte>(VodFiles.Paths);
        var failures = new ConcurrentQueue<string>();
        Parallel.ForEach(movies, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken }, movie =>
        {
            RefreshImage(movie, movie.LocalPoster, "poster", used, failures);
            RefreshImage(movie, movie.LocalBackdrop, "backdrop", used, failures);
        });
        issues.AddRange(failures);

        if (Directory.Exists(DirectoryPath) is false)
        {
            return;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(DirectoryPath))
            {
                if (used.ContainsKey(path) is false && IsCacheEntry(path))
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            issues.Add($"Artwork cache cleanup failed: {exception.Message}");
        }
    }

    private void RefreshImage(MovieFile movie, string? original, string kind, ConcurrentDictionary<string, byte> used, ConcurrentQueue<string> issues)
    {
        if (original is null)
        {
            return;
        }

        var cached = EntryPath(movie.Id, original, kind);
        used.TryAdd(cached, 0);

        try
        {
            if (VodFiles.IsSafePath(movie.Root, original) is false)
            {
                return;
            }

            var source = new FileInfo(original);
            var existing = new FileInfo(cached);

            if (source.Exists is false || source.Length is 0 or > MaxImageBytes ||
                existing.Exists && existing.Length == source.Length && existing.LastWriteTimeUtc == source.LastWriteTimeUtc)
            {
                return;
            }

            Directory.CreateDirectory(DirectoryPath);
            var temporary = cached + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                using (var input = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                }

                File.SetLastWriteTimeUtc(temporary, source.LastWriteTimeUtc);
                File.Move(temporary, cached, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            issues.Enqueue($"Artwork cache could not update {Path.GetRelativePath(movie.Root, original)}: {exception.Message}");
        }
    }

    private string EntryPath(int movieId, string original, string kind) => Path.Combine(DirectoryPath, $"{movieId}-{kind}{Path.GetExtension(original).ToLowerInvariant()}");

    private static bool IsCacheEntry(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var index = name.IndexOf('-');

        return index > 0 && name[..index].All(char.IsAsciiDigit) && name[(index + 1)..] is "poster" or "backdrop";
    }
}
