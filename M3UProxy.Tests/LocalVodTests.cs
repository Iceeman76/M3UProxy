using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DotNetLab.M3UProxyApp;
using DotNetLab.M3UProxyApp.LocalVod;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace DotNetLab.M3UProxy.Tests;

public sealed class LocalVodTests
{
    [TestCase("<ratings><rating name=\"imdb\" max=\"10\" default=\"true\"><value>8.1</value></rating></ratings>", 8.1)]
    [TestCase("<ratings><rating name=\"themoviedb\" max=\"100\"><value>82</value></rating></ratings>", 8.2)]
    [TestCase("<ratings><rating name=\"tmdb\"><value>7</value></rating><rating name=\"imdb\" default=\"true\"><value>8.1</value></rating></ratings><rating>6</rating>", 8.1)]
    [TestCase("<ratings><rating name=\"themoviedb\" max=\"0\" default=\"true\"><value>8</value></rating><rating name=\"imdb\"><value>7.5</value></rating></ratings>", 7.5)]
    [TestCase("<ratings><rating name=\"tmdb\"><value>invalid</value></rating></ratings><rating>6,9</rating>", 6.9)]
    public async Task ReadMetadataReadsKodiRatings(string ratings, double expected)
    {
        using var fixture = new MovieFixture();
        var path = Path.Combine(fixture.Root, "movie.nfo");
        await File.WriteAllTextAsync(path, $"<movie><title>Movie</title>{ratings}</movie>");

        Assert.That(VodFiles.ReadMetadata(path, new MovieMetadata("Fallback"))?.Rating, Is.EqualTo(expected).Within(0.0001));
    }

    [Test]
    public async Task ScanReadsExistingXmlAndReportsOnlyActionableNonVideoFiles()
    {
        using var fixture = new MovieFixture();
        var movieFolder = Directory.CreateDirectory(Path.Combine(fixture.Root, "Some Movie")).FullName;
        var discFolder = Directory.CreateDirectory(Path.Combine(fixture.Root, "Disc")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(movieFolder, "video.mkv"), [1, 2]);
        await File.WriteAllTextAsync(Path.Combine(movieFolder, "movie.xml"), """
            <Title><LocalTitle>Arrival</LocalTitle><ProductionYear>2016</ProductionYear><Overview>Plot</Overview>
            <Genres><Genre>Science fiction</Genre></Genres><Persons><Person><Type>Actor</Type><Name>Amy Adams</Name></Person></Persons>
            <IMDbId>tt2543164</IMDbId><TMDbId>329865</TMDbId><IMDBrating>7.9</IMDBrating></Title>
            """);
        await File.WriteAllTextAsync(Path.Combine(movieFolder, "readme.txt"), "Other file");
        await File.WriteAllBytesAsync(Path.Combine(movieFolder, "copy.r00"), [1, 2]);
        await File.WriteAllBytesAsync(Path.Combine(discFolder, "disc.iso"), [1, 2]);
        await File.WriteAllBytesAsync(Path.Combine(fixture.Root, "unknown.mkv"), [3, 4]);
        using var library = fixture.CreateLibrary();
        await library.ScanAsync(default);
        var movie = library.Movies.Single(entry => entry.Details.Title is "Arrival");
        var report = await File.ReadAllTextAsync(Path.ChangeExtension(fixture.CatalogPath, ".report.txt"));

        Assert.Multiple(() =>
        {
            Assert.That(movie.Details.Year, Is.EqualTo(2016));
            Assert.That(movie.Details.Cast, Is.EqualTo(new[] { "Amy Adams" }));
            Assert.That(movie.Details.TmdbId, Is.EqualTo(329865));
            Assert.That(movie.Details.ImdbId, Is.EqualTo("tt2543164"));
            Assert.That(movie.NeedsMatch, Is.False);
            Assert.That(report, Does.Contain("Need metadata: 1").And.Contain("Scan issues: 1").And.Contain("disc.iso").And.Not.Contain("readme.txt").And.Not.Contain("copy.r00"));
        });
    }

    [Test]
    public async Task ScanReadsSidecarEditsAndPreservesTheIdAcrossAManualRename()
    {
        using var fixture = new MovieFixture();
        var source = Path.Combine(fixture.Root, "rip.mkv");
        var destination = Path.Combine(fixture.Root, "Arrival (2016).mkv");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        using var library = fixture.CreateLibrary();
        await library.ScanAsync(default);
        var id = library.Movies.Single().Id;
        File.Move(source, destination);
        await File.WriteAllTextAsync(Path.ChangeExtension(destination, ".nfo"), "<movie><title>Arrival</title><year>2016</year><plot>A film.</plot></movie>");
        await library.ScanAsync(default);
        var updated = library.Movies.Single();
        using var restored = fixture.CreateLibrary();
        restored.Load();
        Directory.Move(fixture.Root, fixture.Root + "-offline");
        await restored.ScanAsync(default);

        Assert.Multiple(() =>
        {
            Assert.That(updated.Id, Is.EqualTo(id));
            Assert.That(updated.Path, Is.EqualTo(destination));
            Assert.That(updated.Details.Plot, Is.EqualTo("A film."));
            Assert.That(updated.NeedsMatch, Is.False);
            Assert.That(restored.Movies.Single().Id, Is.EqualTo(id));
        });
    }

    [Test]
    public async Task MetadataRefreshUsesAnExplicitIdAndUpdatesRatingAfterOneWeek()
    {
        using var fixture = new MovieFixture();
        await File.WriteAllBytesAsync(Path.Combine(fixture.Root, "Arrival (2016).mkv"), [1]);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "Arrival (2016).nfo"), "<movie><title>Min film</title><plot>Lokal handling</plot><uniqueid type=\"tmdb\">329865</uniqueid></movie>");
        using var handler = new TmdbHandler();
        using var http = new HttpClient(handler);
        var time = new TestTime();
        using var library = fixture.CreateLibrary(new VodMetadataClient(http, "test"), time);
        await library.ScanAsync(default);
        handler.Vote = "8.3";
        time.Now = time.Now.AddDays(6);
        await library.ScanAsync(default);
        Assert.That(library.Movies.Single().Details.Rating, Is.EqualTo(7.9));
        time.Now = time.Now.AddDays(1);
        await library.ScanAsync(default);
        var details = library.Movies.Single().Details;

        Assert.Multiple(() =>
        {
            Assert.That(details.Title, Is.EqualTo("Min film"));
            Assert.That(details.Plot, Is.EqualTo("Lokal handling"));
            Assert.That(details.Rating, Is.EqualTo(8.3));
            Assert.That(handler.Paths, Is.EqualTo(new[] { "/3/movie/329865", "/3/movie/329865" }));
        });
    }

    [Test]
    public void AutomaticMatchRejectsAnAmbiguousTitleWithoutAYear()
    {
        VodMetadataClient.Match[] matches = [new(1, "Dune", "Dune", 1984), new(2, "Dune", "Dune", 2021)];

        Assert.Multiple(() =>
        {
            Assert.That(VodMetadataClient.SelectMatch(new MovieMetadata("Dune"), matches), Is.Null);
            Assert.That(VodMetadataClient.SelectMatch(new MovieMetadata("Dune", 2021), matches), Is.EqualTo(2));
        });
    }

    [Test]
    public void PlaylistsMigrateLegacyFoldersAndRejectDuplicateRoutingCredentials()
    {
        using var fixture = new MovieFixture();
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LocalVod:Enabled"] = "true",
            ["LocalVod:MovieFolders:0"] = fixture.Root
        }).Build();
        var local = PlaylistConfiguration.LoadLocal(configuration);
        var external = new[] { ProxyTestFactory.CreateSource("local", "local") };

        Assert.Multiple(() =>
        {
            Assert.That(local.Single().MovieFolder, Is.EqualTo(fixture.Root));
            Assert.That(local.Single().Username, Is.EqualTo("local"));
            Assert.That(PlaylistConfiguration.Load(configuration), Is.Empty);
            Assert.That(() => PlaylistConfiguration.ValidateSources(external, local), Throws.InvalidOperationException);
        });
    }

    [Test]
    public void LocalMovieActivityGroupsOverlappingRangesAndExpiresWhenIdle()
    {
        var time = new TestTime();
        var traffic = new ProxyTraffic(time);
        var playlist = new LocalMoviePlaylist("My films", "movies", "movies", "test", false);
        var movie = new MovieFile(1, "movies", "Arrival.mkv", new MovieMetadata("Arrival"), null, null);
        var client = new ClientDetails("192.0.2.1", "Player");
        var first = traffic.TrackLocalMovie(playlist, movie, client);
        var second = traffic.TrackLocalMovie(playlist, movie, client);
        first();
        time.Now = time.Now.AddMinutes(1);
        Assert.That(traffic.GetLocalMovies().Single().WaitingForRequest, Is.False);
        second();
        time.Now = time.Now.AddSeconds(25);
        Assert.That(traffic.GetLocalMovies().Single().WaitingForRequest, Is.True);
        var resumed = traffic.TrackLocalMovie(playlist, movie, client);
        Assert.That(traffic.GetLocalMovies().Single().WaitingForRequest, Is.False);
        resumed();
        time.Now = time.Now.AddSeconds(30);
        Assert.That(traffic.GetLocalMovies(), Is.Empty);
    }

    [Test]
    public async Task CachedArtworkSurvivesAProxyRestartWithAnUnavailableMovieFolder()
    {
        using var fixture = new MovieFixture();
        var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "Arrival")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "Arrival (2016).mkv"), [1]);
        await File.WriteAllBytesAsync(Path.Combine(folder, "poster.jpg"), [2, 3]);
        using var library = fixture.CreateLibrary();
        await library.ScanAsync(default);
        var movie = library.Movies.Single();
        var image = library.Artwork.Find(movie.Id, movie.LocalPoster!, "poster");
        Assert.That(image, Is.Not.Null);
        Directory.Move(fixture.Root, fixture.Root + "-offline");
        using var restored = fixture.CreateLibrary();
        restored.Load();
        await restored.ScanAsync(default);
        var cached = restored.Artwork.Find(movie.Id, movie.LocalPoster!, "poster");

        Assert.That(cached, Is.EqualTo(image));
        Assert.That(await File.ReadAllBytesAsync(cached!), Is.EqualTo(new byte[] { 2, 3 }));
    }

    [Test]
    public async Task FolderPlaylistUsesTheProxyPortAndRequiresItsOwnCredentials()
    {
        using var fixture = new MovieFixture();
        var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "Arrival")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "Arrival (2016).mkv"), [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(Path.Combine(folder, "poster.jpg"), [5, 6]);
        await File.WriteAllTextAsync(Path.Combine(folder, "movie.nfo"), "<movie><title>Arrival</title><watched>true</watched><genre>Drama</genre><genre>Sci-Fi</genre><genre>Science Fiction</genre><ratings><rating name=\"imdb\" max=\"10\" default=\"true\"><value>8.1</value></rating></ratings></movie>");
        await File.WriteAllBytesAsync(Path.Combine(fixture.Root, "High Noon (1952).mkv"), [7]);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "High Noon (1952).nfo"), "<movie><title>High Noon</title><genre>Western</genre><genre>Drama</genre></movie>");
        await File.WriteAllBytesAsync(Path.Combine(fixture.Root, "The Apartment (1960).mkv"), [8]);
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "The Apartment (1960).nfo"), "<movie><title>The Apartment</title><genre>Comedy</genre></movie>");
        await File.WriteAllBytesAsync(Path.Combine(fixture.Root, "Unlisted Movie.mkv"), [9]);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var settings = Path.Combine(fixture.Home, "appsettings.json");
        await File.WriteAllTextAsync(settings, JsonSerializer.Serialize(new
        {
            Proxy = new { ListenUrl = $"http://127.0.0.1:{port}", PublicBaseUrl = $"http://127.0.0.1:{port}" },
            Logging = new { Console = new { Enabled = false }, File = new { Enabled = true, Path = Path.Combine(fixture.Home, "proxy.log") } },
            Playlists = new[] { new { Name = "My films", MovieFolder = fixture.Root, Username = "movies", Password = "test", UseTmdb = false } }
        }));
        var configuration = ApplicationConfiguration.Load(settings);
        using var loaded = (IDisposable)configuration;
        using var logging = ApplicationLogging.Create(configuration);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new TestTime();
        var traffic = new ProxyTraffic(time);
        var proxy = ProxyMode.RunInstanceAsync(configuration, stop.Token, logging, false, false, settings, null, () => running.SetResult(), traffic);

        try
        {
            var completed = await Task.WhenAny(running.Task, proxy).WaitAsync(stop.Token);

            if (completed == proxy)
            {
                await proxy;
            }

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            const string credentials = "username=movies&password=test";
            using var login = JsonDocument.Parse(await client.GetStringAsync("/player_api.php?" + credentials, stop.Token));
            var movie = await WaitForMovieAsync(client, credentials, stop.Token);
            var id = movie.GetProperty("stream_id").GetInt32();
            var playlist = await client.GetStringAsync("/get.php?" + credentials, stop.Token);
            using var categories = JsonDocument.Parse(await client.GetStringAsync("/player_api.php?action=get_vod_categories&" + credentials, stop.Token));
            var categoryIds = categories.RootElement.EnumerateArray().ToDictionary(
                category => category.GetProperty("category_name").GetString()!, category => category.GetProperty("category_id").GetString());
            using var all = JsonDocument.Parse(await client.GetStringAsync("/player_api.php?action=get_vod_streams&" + credentials, stop.Token));
            using var movieInfo = JsonDocument.Parse(await client.GetStringAsync($"/player_api.php?action=get_vod_info&vod_id={id}&{credentials}", stop.Token));
            using var western = JsonDocument.Parse(await client.GetStringAsync($"/player_api.php?action=get_vod_streams&category_id={categoryIds["Western"]}&{credentials}", stop.Token));
            using var scienceFiction = JsonDocument.Parse(await client.GetStringAsync($"/player_api.php?action=get_vod_streams&category_id={categoryIds["Science Fiction"]}&{credentials}", stop.Token));
            using var unknownCategory = JsonDocument.Parse(await client.GetStringAsync($"/player_api.php?action=get_vod_streams&category_id=missing&{credentials}", stop.Token));
            var image = await client.GetByteArrayAsync(movie.GetProperty("stream_icon").GetString(), stop.Token);
            using var head = new HttpRequestMessage(HttpMethod.Head, $"/movie/movies/test/{id}.mkv");
            using var headResponse = await client.SendAsync(head, stop.Token);
            using var invalidRange = new HttpRequestMessage(HttpMethod.Get, $"/movie/movies/test/{id}.mkv");
            invalidRange.Headers.Range = new RangeHeaderValue(10, 20);
            using var invalidResponse = await client.SendAsync(invalidRange, stop.Token);
            using var beforeStream = JsonDocument.Parse(await client.GetStringAsync("/_dashboard/status", stop.Token));
            using var range = new HttpRequestMessage(HttpMethod.Get, $"/movie/movies/test/{id}.mkv");
            range.Headers.Range = new RangeHeaderValue(1, 2);
            using var response = await client.SendAsync(range, stop.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(stop.Token);

            while (traffic.GetLocalMovies().Any(movieStatus => movieStatus.WaitingForRequest is false))
            {
                await Task.Delay(10, stop.Token);
            }

            time.Now = time.Now.AddSeconds(1);
            using var afterStream = JsonDocument.Parse(await client.GetStringAsync("/_dashboard/status", stop.Token));
            var active = afterStream.RootElement.GetProperty("activeStreams").EnumerateArray().Single();
            using var rejected = await client.GetAsync($"/movie/movies/wrong/{id}.mkv?{credentials}", stop.Token);
            using var noAdmin = await client.GetAsync("/_settings/local-vod", stop.Token);
            using var editable = await client.GetAsync("/_settings/config/playlists", stop.Token);
            var playlistsPage = await client.GetStringAsync("/?section=playlists", stop.Token);
            var logControls = await client.GetStringAsync("/?section=logs", stop.Token);
            var localLogs = await client.GetStringAsync("/_logs?playlist=0", stop.Token);

            Assert.Multiple(() =>
            {
                Assert.That(login.RootElement.GetProperty("user_info").GetProperty("auth").GetInt32(), Is.EqualTo(1));
                Assert.That(playlist, Does.Contain($"/movie/movies/test/{id}.mkv").And.Not.Contain(fixture.Root));
                Assert.That(playlist, Does.Contain("group-title=\"Western\",High Noon"));
                Assert.That(categoryIds.Keys, Is.EqualTo(new[] { "Comedy", "Drama", "Science Fiction", "Western", "Uncategorized" }));
                Assert.That(all.RootElement.GetArrayLength(), Is.EqualTo(4));
                Assert.That(movie.GetProperty("name").GetString(), Is.EqualTo("Arrival"));
                Assert.That(movieInfo.RootElement.GetProperty("info").GetProperty("o_name").GetString(), Is.EqualTo("Arrival"));
                Assert.That(movie.GetProperty("rating").GetString(), Is.EqualTo("8.1"));
                Assert.That(movieInfo.RootElement.GetProperty("info").GetProperty("rating").GetString(), Is.EqualTo("8.1"));
                Assert.That(western.RootElement.EnumerateArray().Single().GetProperty("name").GetString(), Is.EqualTo("High Noon"));
                Assert.That(scienceFiction.RootElement.EnumerateArray().Single().GetProperty("stream_id").GetInt32(), Is.EqualTo(id));
                Assert.That(scienceFiction.RootElement[0].GetProperty("category_id").GetString(), Is.EqualTo(categoryIds["Science Fiction"]));
                Assert.That(movie.GetProperty("category_ids").GetArrayLength(), Is.EqualTo(2));
                Assert.That(unknownCategory.RootElement.GetArrayLength(), Is.Zero);
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
                Assert.That(headResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(invalidResponse.StatusCode, Is.EqualTo(HttpStatusCode.RequestedRangeNotSatisfiable));
                Assert.That(beforeStream.RootElement.GetProperty("activeStreams").GetArrayLength(), Is.Zero);
                Assert.That(afterStream.RootElement.GetProperty("mediaBytesPerSecond").EnumerateArray().Select(sample => sample.GetInt64()), Is.EqualTo(Enumerable.Repeat(0L, 59).Append(2L)));
                Assert.That(active.GetProperty("playlist").GetString(), Is.EqualTo("My films"));
                Assert.That(active.GetProperty("title").GetString(), Is.EqualTo("Arrival"));
                Assert.That(active.GetProperty("detail").GetString(), Is.EqualTo("Waiting for the next request"));
                Assert.That(bytes, Is.EqualTo(new byte[] { 2, 3 }));
                Assert.That(image, Is.EqualTo(new byte[] { 5, 6 }));
                Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(noAdmin.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
                Assert.That(editable.Headers.GetValues("X-M3UProxy-Running-Playlists").Single(), Is.EqualTo("0"));
                Assert.That(playlistsPage, Does.Contain("My films").And.Contain("Movie folder"));
                Assert.That(logControls, Does.Contain("<option value=\"0\">My films</option>"));
                Assert.That(localLogs, Does.Contain("movie artwork").And.Contain("movie stream"));
            });
        }
        finally
        {
            await stop.CancelAsync();
            await proxy.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task<JsonElement> WaitForMovieAsync(HttpClient client, string credentials, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var listings = JsonDocument.Parse(await client.GetStringAsync("/player_api.php?action=get_vod_streams&" + credentials, cancellationToken));

            if (listings.RootElement.GetArrayLength() > 0)
            {
                return listings.RootElement[0].Clone();
            }

            await Task.Delay(50, cancellationToken);
        }
    }

    private sealed class MovieFixture : IDisposable
    {
        private readonly HttpClient http = new();
        public string Home { get; } = Path.Combine(Path.GetTempPath(), "m3uproxy-vod-" + Guid.NewGuid().ToString("N"));
        public string Root { get; }
        public string CatalogPath => Path.Combine(Home, "catalog", "movies.json");

        public MovieFixture()
        {
            Root = Directory.CreateDirectory(Path.Combine(Home, "source")).FullName;
        }

        public VodLibrary CreateLibrary(VodMetadataClient? metadata = null, TimeProvider? time = null) =>
            new(new LocalMoviePlaylist("Movies", Root, "local", "local", true), CatalogPath, metadata ?? new VodMetadataClient(http, null), time ?? TimeProvider.System, NullLogger<VodLibrary>.Instance);

        public void Dispose()
        {
            http.Dispose();
            Directory.Delete(Home, recursive: true);
        }
    }

    private sealed class TestTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TmdbHandler : HttpMessageHandler
    {
        public string Vote { get; set; } = "7.9";
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            var json = $$"""{"id":329865,"title":"Arrival","original_title":"Arrival","release_date":"2016-11-11","overview":"TMDB plot","vote_average":{{Vote}},"vote_count":100}""";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
