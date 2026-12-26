using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp.LocalVod;

internal sealed partial class VodProvider(VodLibrary library, Uri address, LocalMoviePlaylist playlist, TimeProvider time, ProxyTraffic traffic)
{
    private volatile VodGenres? indexedGenres;
    public string Name => playlist.Name;

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        context.Response.Headers.ContentSecurityPolicy = "sandbox; frame-ancestors 'none'";
        context.Response.Headers.XContentTypeOptions = "nosniff";

        if (HttpMethods.IsGet(request.Method) is false && HttpMethods.IsHead(request.Method) is false)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "GET, HEAD";

            return;
        }

        var path = request.Path.Value ?? "/";
        MovieFile? movie = null;
        var response = path.ToLowerInvariant() switch
        {
            "/player_api.php" => Api(request),
            "/get.php" => Results.Text(Playlist(), "audio/x-mpegurl", Encoding.UTF8),
            "/xmltv.php" => Results.Text("<?xml version=\"1.0\" encoding=\"UTF-8\"?><tv/>", "application/xml", Encoding.UTF8),
            _ => OpenMedia(context, path, out movie)
        };
        if (movie is not null && HttpMethods.IsGet(request.Method))
        {
            Action? finish = null;
            context.Response.OnStarting(() =>
            {
                if (context.Response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status206PartialContent && context.Response.ContentLength is > 0)
                {
                    finish = traffic.TrackLocalMovie(playlist, movie, ClientDetails.FromRequest(context));
                }

                return Task.CompletedTask;
            });

            try
            {
                await traffic.TrackMediaAsync(context, () => response.ExecuteAsync(context));
            }
            finally
            {
                finish?.Invoke();
            }

            return;
        }

        await response.ExecuteAsync(context);
    }

    private IResult Api(HttpRequest request)
    {
        var action = request.Query["action"].ToString();

        return action switch
        {
            "" => Results.Json(new
            {
                user_info = new
                {
                    username = playlist.Username, password = playlist.Password, auth = 1,
                    status = "Active", message = playlist.Name, exp_date = (string?)null, is_trial = "0", active_cons = "0", max_connections = "0",
                    created_at = "0", allowed_output_formats = new[] { "ts", "m3u8" }
                },
                server_info = new
                {
                    url = address.Host, port = address.Port.ToString(CultureInfo.InvariantCulture), https_port = "",
                    server_protocol = address.Scheme, rtmp_port = "", timezone = "UTC", timestamp_now = time.GetUtcNow().ToUnixTimeSeconds(),
                    time_now = time.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                }
            }),
            "get_vod_categories" => Results.Json(GetGenres().Categories.Select(genre => new { category_id = genre.CategoryId, category_name = genre.Name, parent_id = 0 })),
            "get_vod_streams" => Results.Json(MovieList(request.Query["category_id"])),
            "get_vod_info" => MovieInfo(request.Query["vod_id"]),
            "get_live_categories" or "get_live_streams" or "get_series_categories" or "get_series" or "get_series_info" => Results.Json(Array.Empty<object>()),
            "get_short_epg" or "get_simple_data_table" => Results.Json(new { epg_listings = Array.Empty<object>() }),
            _ => Results.NotFound()
        };
    }

    private object[] MovieList(string? category)
    {
        var index = GetGenres();
        var all = category is null or "" or "0";
        var selected = all ? null : index.Categories.FirstOrDefault(genre => genre.CategoryId == category);

        if (all is false && selected is null)
        {
            return [];
        }

        return index.Movies.OrderBy(movie => movie.Details.Title, StringComparer.OrdinalIgnoreCase)
            .Select(movie => (Movie: movie, Genres: index.ForMovie(movie))).Where(entry => selected is null || entry.Genres.Contains(selected))
            .Select((entry, position) =>
            {
                var movie = entry.Movie;
                var details = movie.Details;

                return (object)new
                {
                    num = position + 1, name = details.Title, title = details.Title, year = details.Year, stream_type = "movie", stream_id = movie.Id,
                    stream_icon = Artwork(movie, false), rating = Vote(details.Rating), rating_5based = details.Rating / 2,
                    category_id = (selected ?? entry.Genres[0]).CategoryId, category_ids = entry.Genres.Select(genre => genre.Id).ToArray(),
                    container_extension = Extension(movie), tmdb = details.TmdbId, direct_source = "", added = "0"
                };
            }).ToArray();
    }

    private IResult MovieInfo(string? value)
    {
        var index = GetGenres();

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) is false || index.Movies.FirstOrDefault(movie => movie.Id == id) is not { } movie)
        {
            return Results.NotFound();
        }

        var details = movie.Details;
        var poster = Artwork(movie, false);
        var backdrop = Artwork(movie, true);
        var genres = index.ForMovie(movie);

        return Results.Json(new
        {
            info = new
            {
                name = details.Title, o_name = details.Title, movie_image = poster, cover_big = poster,
                backdrop_path = backdrop.Length == 0 ? Array.Empty<string>() : new[] { backdrop },
                plot = details.Plot ?? "", description = details.Plot ?? "", cast = string.Join(", ", details.Cast ?? []),
                actors = string.Join(", ", details.Cast ?? []), director = details.Director ?? "", genre = string.Join(", ", details.Genres ?? []),
                rating = Vote(details.Rating), rating_5based = details.Rating / 2, year = details.Year,
                tmdb_id = details.TmdbId, tmdb = details.TmdbId, imdb_id = details.ImdbId
            },
            movie_data = new
            {
                stream_id = movie.Id, name = details.Title, added = "0", category_id = genres[0].CategoryId, category_ids = genres.Select(genre => genre.Id).ToArray(),
                container_extension = Extension(movie), direct_source = ""
            }
        });
    }

    private string Playlist()
    {
        var content = new StringBuilder("#EXTM3U\n");
        var index = GetGenres();

        foreach (var movie in index.Movies.OrderBy(movie => movie.Details.Title, StringComparer.OrdinalIgnoreCase))
        {
            var title = string.Concat(movie.Details.Title.Select(character => char.IsControl(character) ? ' ' : character));
            var logo = Artwork(movie, false);
            var group = index.ForMovie(movie)[0].Name.Replace('"', '\'');
            content.AppendLine($"#EXTINF:-1 tvg-logo=\"{logo}\" group-title=\"{group}\",{title}");
            content.AppendLine(new Uri(address, MoviePath($"{movie.Id}.{Extension(movie)}")).AbsoluteUri);
        }

        return content.ToString();
    }

    private IResult OpenMedia(HttpContext context, string path, out MovieFile? movieFile)
    {
        movieFile = null;
        var parts = path.Split('/');

        if (parts is ["", "movie", _, _, var imageId, var kind] && int.TryParse(imageId, NumberStyles.None, CultureInfo.InvariantCulture, out var artworkId) &&
            library.GetMovie(artworkId) is { } artwork && kind is "poster" or "backdrop")
        {
            var image = kind is "poster" ? artwork.LocalPoster : artwork.LocalBackdrop;

            if (image is null)
            {
                return Results.NotFound();
            }

            return library.Artwork.Find(artwork.Id, image, kind) is { } cached
                ? Open(context, library.Artwork.DirectoryPath, cached) : Open(context, artwork.Root, image);
        }

        var entry = parts switch
        {
            ["", "movie", _, _, var movie] => movie,
            ["", _, _, var legacy] => legacy,
            _ => ""
        };
        var match = StreamName().Match(entry);

        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && library.GetMovie(id) is { } file &&
            (match.Groups[2].Success is false || Extension(file).Equals(match.Groups[2].Value, StringComparison.OrdinalIgnoreCase)))
        {
            movieFile = file;

            return Open(context, file.Root, file.Path);
        }

        return Results.NotFound();
    }

    private static IResult Open(HttpContext context, string root, string path)
    {
        try
        {
            if (VodFiles.IsSafePath(root, path) is false)
            {
                ProxyRequestLogger.SetFailure(context, "missing_file");

                return Results.NotFound();
            }

            return Results.File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous), VodFiles.ContentType(path), enableRangeProcessing: true);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            ProxyRequestLogger.SetFailure(context, "missing_file");

            return Results.NotFound();
        }
        catch (UnauthorizedAccessException)
        {
            ProxyRequestLogger.SetFailure(context, "file_access_denied");

            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (IOException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private string Artwork(MovieFile movie, bool backdrop) => (backdrop ? movie.LocalBackdrop : movie.LocalPoster) is not null
        ? new Uri(address, MoviePath($"{movie.Id}/{(backdrop ? "backdrop" : "poster")}")).AbsoluteUri
        : (backdrop ? movie.Details.Backdrop : movie.Details.Poster) ?? "";

    private string MoviePath(string entry) => $"movie/{Uri.EscapeDataString(playlist.Username)}/{Uri.EscapeDataString(playlist.Password)}/{entry}";

    private VodGenres GetGenres()
    {
        var movies = library.Movies;
        var index = indexedGenres;

        if (index?.Movies != movies)
        {
            indexedGenres = index = new VodGenres(movies);
        }

        return index;
    }

    private static string Extension(MovieFile movie) => Path.GetExtension(movie.Path)[1..].ToLowerInvariant();
    private static string? Vote(double? vote) => vote?.ToString("0.0", CultureInfo.InvariantCulture);

    public static (string? Username, string? Password) Credentials(HttpRequest request)
    {
        var path = request.Path.Value ?? "/";

        return path.ToLowerInvariant() switch
        {
            "/get.php" or "/player_api.php" or "/xmltv.php" => (request.Query["username"].FirstOrDefault(), request.Query["password"].FirstOrDefault()),
            _ => ProxySourceResolver.GetPathCredentials(path)
        };
    }

    [GeneratedRegex(@"^(\d+)(?:\.([a-zA-Z0-9]+))?$", RegexOptions.CultureInvariant)]
    private static partial Regex StreamName();
}

