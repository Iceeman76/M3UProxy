using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;

namespace DotNetLab.M3UProxyApp.LocalVod;

internal sealed class VodMetadataClient(HttpClient http, string? token)
{
    public bool Enabled => string.IsNullOrWhiteSpace(token) is false;

    public async Task<Match[]> SearchAsync(string title, int? year, CancellationToken cancellationToken)
    {
        var matches = await FetchAsync<SearchResult>($"search/movie?query={Uri.EscapeDataString(title)}&language=sv-SE&include_adult=true{(year is { } value ? $"&year={value}" : "")}", cancellationToken);

        return matches?.Results.Select(movie => new Match(movie.Id, movie.Title, movie.OriginalTitle, GetYear(movie.ReleaseDate))).ToArray() ?? [];
    }

    public async Task<int?> FindMovieIdAsync(string imdbId, CancellationToken cancellationToken)
    {
        var result = await FetchAsync<FindResult>($"find/{Uri.EscapeDataString(imdbId)}?external_source=imdb_id", cancellationToken);

        return result?.MovieResults is [var match] ? match.Id : null;
    }

    public async Task<MovieMetadata?> GetAsync(int id, CancellationToken cancellationToken)
    {
        var movie = await FetchAsync<TmdbMovie>($"movie/{id}?language=sv-SE&append_to_response=credits", cancellationToken);

        if (movie is null)
        {
            return null;
        }

        var plot = Clean(movie.Overview);

        if (plot is null)
        {
            var english = await FetchAsync<TmdbMovie>($"movie/{id}?language=en-US", cancellationToken);
            plot = Clean(english?.Overview);
        }

        return new MovieMetadata(movie.Title, GetYear(movie.ReleaseDate), plot, movie.Genres?.Select(genre => genre.Name).ToArray(),
            movie.Credits?.Cast.Take(20).Select(person => person.Name).ToArray(),
            movie.Credits?.Crew.FirstOrDefault(person => person.Job is "Director")?.Name,
            Image(movie.PosterPath, "w500"), Image(movie.BackdropPath, "w780"), movie.Id, movie.VoteCount > 0 ? movie.VoteAverage : null);
    }

    public static int? SelectMatch(MovieMetadata movie, IEnumerable<Match> matches)
    {
        var title = Normalize(movie.Title);
        var exact = matches.Where(match => (movie.Year is null || match.Year == movie.Year) &&
            (Normalize(match.Title) == title || Normalize(match.OriginalTitle) == title)).Take(2).ToArray();

        return exact is [var match] ? match.Id : null;
    }

    private async Task<T?> FetchAsync<T>(string endpoint, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("https://api.themoviedb.org/3/" + endpoint));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, cancellationToken);

        if (response.StatusCode is System.Net.HttpStatusCode.NotFound)
        {
            return default;
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
    }

    private static string Normalize(string title) => string.Concat(title.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? Image(string? path, string size) => path is { Length: > 1 } && path[0] is '/' && path[1..].All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-') ? $"https://image.tmdb.org/t/p/{size}{path}" : null;
    private static int? GetYear(string? date) => date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), CultureInfo.InvariantCulture, out var year) ? year : null;

    internal sealed record Match(int Id, string Title, string OriginalTitle, int? Year);
    private sealed record SearchResult(TmdbMovie[] Results);
    private sealed record FindResult([property: JsonPropertyName("movie_results")] TmdbMovie[] MovieResults);
    private sealed record Person(string Name, string? Job = null);
    private sealed record Genre(string Name);
    private sealed record Credits(Person[] Cast, Person[] Crew);
    private sealed record TmdbMovie(int Id, string Title, [property: JsonPropertyName("original_title")] string OriginalTitle,
        [property: JsonPropertyName("release_date")] string? ReleaseDate, string? Overview, Genre[]? Genres, Credits? Credits,
        [property: JsonPropertyName("poster_path")] string? PosterPath, [property: JsonPropertyName("backdrop_path")] string? BackdropPath,
        [property: JsonPropertyName("vote_average")] double VoteAverage, [property: JsonPropertyName("vote_count")] int VoteCount);
}
