using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DotNetLab.M3UProxyApp.LocalVod;

internal sealed class VodGenres
{
    private const string Uncategorized = "Uncategorized";
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Sci-Fi"] = "Science Fiction",
        ["Sci Fi"] = "Science Fiction",
        ["SF"] = "Science Fiction",
        ["Science fiction"] = "Science Fiction",
        ["TV Movie"] = "TV Movie",
        ["Västern"] = "Western",
        ["Komedi"] = "Comedy",
        ["Äventyr"] = "Adventure",
        ["Skräck"] = "Horror",
        ["Dokumentär"] = "Documentary",
        ["Animerat"] = "Animation",
        ["Familj"] = "Family",
        ["Krig"] = "War",
        ["Romantik"] = "Romance"
    };

    private readonly Dictionary<int, VodGenre[]> byMovie;
    public MovieFile[] Movies { get; }
    public VodGenre[] Categories { get; }

    public VodGenres(MovieFile[] movies)
    {
        Movies = movies;
        var genresByMovie = movies.ToDictionary(movie => movie.Id, GetNames);
        var names = genresByMovie.Values.SelectMany(names => names).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        var assigned = new HashSet<int>();
        var genres = new Dictionary<string, VodGenre>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant()));
            var id = Math.Max(1, BinaryPrimitives.ReadInt32BigEndian(hash) & int.MaxValue);

            while (assigned.Add(id) is false)
            {
                id = id == int.MaxValue ? 1 : id + 1;
            }

            genres.Add(name, new VodGenre(id, name));
        }

        Categories = genres.Values.OrderBy(genre => genre.Name == Uncategorized).ThenBy(genre => genre.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        byMovie = genresByMovie.ToDictionary(entry => entry.Key, entry => entry.Value.Select(name => genres[name]).ToArray());
    }

    public VodGenre[] ForMovie(MovieFile movie) => byMovie[movie.Id];

    private static string[] GetNames(MovieFile movie)
    {
        var names = (movie.Details.Genres ?? []).Select(Normalize).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        return names.Length > 0 ? names : [Uncategorized];
    }

    private static string Normalize(string value)
    {
        var name = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        return Aliases.TryGetValue(name, out var canonical) ? canonical : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.ToLowerInvariant());
    }
}

internal sealed record VodGenre(int Id, string Name)
{
    public string CategoryId => Id.ToString(CultureInfo.InvariantCulture);
}
