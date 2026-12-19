using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.StaticFiles;

namespace DotNetLab.M3UProxyApp.LocalVod;

internal sealed record MovieMetadata(string Title, int? Year = null, string? Plot = null, string[]? Genres = null, string[]? Cast = null,
    string? Director = null, string? Poster = null, string? Backdrop = null, int? TmdbId = null, double? Rating = null, bool HasExplicitTitle = false, string? ImdbId = null)
{
    [JsonIgnore]
    public bool HasDetails => HasExplicitTitle || Plot is not null || Genres is { Length: > 0 } || Cast is { Length: > 0 };
}

internal sealed record MovieFile(int Id, string Root, string Path, MovieMetadata Local, MovieMetadata? Online, DateTimeOffset? CheckedAt,
    bool NeedsMatch = true, string? LocalPoster = null, string? LocalBackdrop = null, long? Length = null, DateTime? WriteTimeUtc = null,
    string? AlternateTitle = null, int? AlternateYear = null)
{
    [JsonIgnore]
    public MovieMetadata Details => Online is { } online
        ? Local with
        {
            Title = Local.HasExplicitTitle ? Local.Title : online.Title,
            Year = Local.Year ?? online.Year, Plot = Local.Plot ?? online.Plot, Genres = Local.Genres ?? online.Genres,
            Cast = Local.Cast ?? online.Cast, Director = Local.Director ?? online.Director, Rating = online.Rating ?? Local.Rating,
            Poster = Local.Poster ?? online.Poster, Backdrop = Local.Backdrop ?? online.Backdrop, TmdbId = online.TmdbId
        }
        : Local;
}

internal static partial class VodFiles
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".m4v", ".avi", ".mov", ".wmv", ".mpg", ".mpeg", ".ts", ".m2ts", ".webm", ".vob", ".flv" };
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    public static StringComparer Paths { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsVideo(string path) => VideoExtensions.Contains(Path.GetExtension(path));
    public static bool IsDiscImage(string extension) => extension.Equals(".iso", StringComparison.OrdinalIgnoreCase) || extension.Equals(".img", StringComparison.OrdinalIgnoreCase);
    public static bool IsArchive(string extension) => extension.ToLowerInvariant() is ".rar" or ".zip" or ".7z" ||
        extension is ['.', 'r' or 'R', var first, var second] && char.IsAsciiDigit(first) && char.IsAsciiDigit(second);
    public static bool IsGenericTitle(string title) => title.ToLowerInvariant() is "movie" or "video" or "feature" or "disc" || title.All(char.IsAsciiDigit);
    public static bool HasReleaseTag(string name) => ReleaseSuffix().IsMatch(NormalizeName(name));
    public static bool IsBelow(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);

        return relative is not ("." or "..") && Path.IsPathRooted(relative) is false && relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) is false;
    }

    public static bool IsSafePath(string root, string path)
    {
        if (IsBelow(root, path) is false)
        {
            return false;
        }

        var current = path;

        while (Paths.Equals(current, root) is false)
        {
            if (Attributes(current) is { } attributes && attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            current = Path.GetDirectoryName(current)!;
        }

        return Attributes(root) is { } rootAttributes && rootAttributes.HasFlag(FileAttributes.ReparsePoint) is false;
    }

    public static FileAttributes? Attributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mkv" => "video/x-matroska",
        ".ts" or ".m2ts" => "video/mp2t",
        _ => ContentTypes.TryGetContentType(path, out var contentType) ? contentType : "application/octet-stream"
    };

    public static MovieMetadata FromName(string name)
    {
        var title = ReleaseSuffix().Replace(NormalizeName(name), "").Trim();
        var year = YearSuffix().Match(title);

        if (year.Success)
        {
            title = title[..year.Index].Trim();
        }

        return new MovieMetadata(title.Length > 0 ? title : name, year.Success ? int.Parse(year.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    public static MovieMetadata? ReadMetadata(string path, MovieMetadata fallback)
    {
        using var stream = File.OpenRead(path);
        using var text = new StreamReader(stream);

        if (Path.GetExtension(path).Equals(".nfo", StringComparison.OrdinalIgnoreCase))
        {
            while (text.Peek() is >= 0 and var character && char.IsWhiteSpace((char)character))
            {
                text.Read();
            }

            if (text.Peek() != '<')
            {
                return null;
            }
        }

        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1024 * 1024 });
        var movie = XDocument.Load(reader).Root;

        return movie?.Name.LocalName switch
        {
            "movie" => ReadNfo(movie, fallback),
            "Title" => ReadTitleXml(movie, fallback),
            _ => throw new XmlException("Unsupported movie metadata document.")
        };
    }

    private static MovieMetadata ReadNfo(XElement movie, MovieMetadata fallback)
    {
        var title = Value(movie, "title");
        var tmdbId = UniqueId(movie, "tmdb") ?? Value(movie, "tmdbid");
        var imdbId = UniqueId(movie, "imdb") ?? Value(movie, "imdbid");
        return fallback with
        {
            Title = title ?? fallback.Title,
            HasExplicitTitle = title is not null,
            Year = int.TryParse(Value(movie, "year"), out var year) ? year : fallback.Year,
            Plot = Value(movie, "plot"),
            Genres = Values(movie.Elements("genre")),
            Cast = Values(movie.Elements("actor").SelectMany(actor => actor.Elements("name"))),
            Director = Value(movie, "director"),
            TmdbId = PositiveId(tmdbId),
            ImdbId = ImdbId(imdbId),
            Rating = ReadNfoRating(movie)
        };
    }

    private static double? ReadNfoRating(XElement movie)
    {
        var ratings = (movie.Element("ratings")?.Elements("rating") ?? []).Select(entry =>
        {
            var name = ((string?)entry.Attribute("name"))?.ToLowerInvariant();
            var primary = bool.TryParse((string?)entry.Attribute("default"), out var preferred) && preferred;
            var maximum = entry.Attribute("max") is { } scale ? ReadNumber(scale.Value) : 10;

            return (Name: name, Primary: primary, Rating: maximum is > 0 and < double.PositiveInfinity ? Rating(Value(entry, "value"), maximum.Value) : null);
        }).Where(entry => entry.Rating is > 0).ToArray();

        return ratings.FirstOrDefault(entry => entry.Primary).Rating
            ?? ratings.FirstOrDefault(entry => entry.Name is "tmdb" or "themoviedb").Rating
            ?? Rating(Value(movie, "rating"))
            ?? ratings.FirstOrDefault().Rating;
    }

    private static MovieMetadata ReadTitleXml(XElement movie, MovieMetadata fallback)
    {
        var title = Value(movie, "LocalTitle") ?? Value(movie, "OriginalTitle");
        var persons = movie.Element("Persons")?.Elements("Person").ToArray() ?? [];
        var cast = persons.Where(person => string.Equals(Value(person, "Type"), "Actor", StringComparison.OrdinalIgnoreCase)).SelectMany(person => person.Elements("Name"));

        return fallback with
        {
            Title = title ?? fallback.Title, HasExplicitTitle = title is not null,
            Year = int.TryParse(Value(movie, "ProductionYear"), out var year) ? year : fallback.Year,
            Plot = Value(movie, "Overview") ?? Value(movie, "Plot") ?? Value(movie, "Synopsis") ?? Value(movie, "Description"),
            Genres = Values(movie.Element("Genres")?.Elements("Genre") ?? []),
            Cast = Values(cast),
            Director = Value(movie, "Director") ?? persons.Where(person => string.Equals(Value(person, "Type"), "Director", StringComparison.OrdinalIgnoreCase)).Select(person => Value(person, "Name")).FirstOrDefault(),
            TmdbId = PositiveId(Value(movie, "TMDbId") ?? Value(movie, "TMDB_ID") ?? Value(movie, "TMDB")),
            ImdbId = ImdbId(Value(movie, "IMDbId") ?? Value(movie, "IMDB_ID") ?? Value(movie, "IMDB")),
            Rating = Rating(Value(movie, "Rating") ?? Value(movie, "IMDBrating")),
            Poster = HttpImage(Value(movie, "PosterURL")),
            Backdrop = HttpImage(Value(movie, "BackdropURL"))
        };
    }

    private static string? UniqueId(XElement movie, string kind) => movie.Elements("uniqueid").FirstOrDefault(id => string.Equals((string?)id.Attribute("type"), kind, StringComparison.OrdinalIgnoreCase))?.Value.Trim();
    private static int? PositiveId(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    private static string? ImdbId(string? value) => value is { Length: > 2 and <= 15 } && value.StartsWith("tt", StringComparison.Ordinal) && value[2..].All(char.IsAsciiDigit) ? value : null;
    private static double? ReadNumber(string? value) => double.TryParse(value?.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
    private static double? Rating(string? value, double maximum = 10) => ReadNumber(value) is { } rating && rating >= 0 && rating <= maximum ? rating / maximum * 10 : null;
    private static string? HttpImage(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    private static string? Value(XElement element, string name) => (string?)element.Element(name) is { } value && string.IsNullOrWhiteSpace(value) is false ? value.Trim() : null;
    private static string[]? Values(IEnumerable<XElement> elements) => elements.Select(element => element.Value.Trim()).Where(value => value.Length > 0).ToArray() is { Length: > 0 } values ? values : null;
    private static string NormalizeName(string name) => name.Replace('_', ' ').Replace('.', ' ');

    [GeneratedRegex(@"\s+(?:\[?(?:\d{3,4}p|2160|4k|bluray|blu-ray|web[- ]?dl|webrip|hdrip|dvdrip|x26[45]|h26[45]|remux|swesub|swe|swedish)\b).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseSuffix();

    [GeneratedRegex(@"\s+[\[(]?((?:19|20)\d{2})[\])]?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex YearSuffix();
}
