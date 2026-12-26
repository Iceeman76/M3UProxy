using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using PuppeteerSharp;

namespace DotNetLab.M3UProxy.Tests;

[Category("BrowserIntegration")]
[NonParallelizable]
public sealed class BrowserIntegrationTests
{
    private const int FileTransferSize = 128 * 1024;
    private static readonly byte[] BinaryContent = Enumerable.Range(0, 200_000).Select(index => (byte)(index % 256)).ToArray();
    private WebApplication application = null!;
    private ChromeContentClient client = null!;
    private string baseUrl = string.Empty;
    private int playlistRequests;
    private int fileTransferRequests;
    private readonly TaskCompletionSource streamStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource finishFileTransfer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<(string Movie, long Started)> movieRequests = new();
    private readonly ConcurrentDictionary<string, int> logoRequests = new();
    private TaskCompletionSource releaseMovieDetails = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int metadataReads;
    private readonly TaskCompletionSource metadataStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource releaseMetadata = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        if (Environment.GetEnvironmentVariable("M3UPROXY_RUN_BROWSER_TESTS") is not "1")
        {
            Assert.Ignore("Set M3UPROXY_RUN_BROWSER_TESTS=1 to run tests that require an installed Chrome browser.");
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        application = builder.Build();
        application.MapGet("/binary", async context =>
        {
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = BinaryContent.Length;
            await context.Response.Body.WriteAsync(BinaryContent, context.RequestAborted);
        });
        application.MapGet("/redirect", context =>
        {
            context.Response.Redirect("/binary");

            return Task.CompletedTask;
        });
        application.MapGet("/range", async context =>
        {
            if (context.Request.Headers.Range.ToString() is not "bytes=10-19")
            {
                context.Response.StatusCode = 400;

                return;
            }

            context.Response.StatusCode = 206;
            context.Response.Headers.ContentRange = "bytes 10-19/200000";
            context.Response.Headers.AcceptRanges = "bytes";
            context.Response.ContentLength = 10;
            await context.Response.Body.WriteAsync(BinaryContent.AsMemory(10, 10), context.RequestAborted);
        });
        application.MapGet("/headers", context => context.Response.WriteAsync($"{context.Request.Headers.AcceptLanguage}|{context.Request.Headers["X-Test"]}"));
        application.MapGet("/set-cookie", context =>
        {
            context.Response.Cookies.Append("test-cookie", "private-context", new CookieOptions { Secure = true, HttpOnly = true });
            context.Response.Redirect("/cookies");

            return Task.CompletedTask;
        });
        application.MapGet("/cookies", context => context.Response.WriteAsync(context.Request.Headers.Cookie.ToString()));
        application.MapGet("/slow", async context =>
        {
            context.Response.ContentType = "application/octet-stream";
            await context.Response.Body.WriteAsync(BinaryContent.AsMemory(0, 65536), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
        });
        application.MapGet("/slow-headers", context => Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted));
        application.MapGet("/unavailable", async context =>
        {
            context.Response.StatusCode = 503;
            await context.Response.WriteAsync("Temporarily unavailable");
        });
        application.MapGet("/get.php", context =>
        {
            if (context.Request.Query["username"].ToString() is not "user" || context.Request.Query["password"].ToString() is not "password")
            {
                context.Response.StatusCode = 401;

                return Task.CompletedTask;
            }

            Interlocked.Increment(ref playlistRequests);

            return context.Response.WriteAsync("#EXTM3U\n#EXTINF:-1,Example\n" + baseUrl + "/movie/user/password/1.ts\n");
        });
        application.MapGet("/xmltv.php", context => context.Response.WriteAsync("<tv></tv>"));
        application.MapGet("/guide.xml", context => context.Response.WriteAsync("<tv generator-info-name=\"override\"></tv>"));
        application.MapGet("/file-transfer/{kind}", async (HttpContext context, string kind) =>
        {
            var finish = finishFileTransfer.Task;
            Interlocked.Increment(ref fileTransferRequests);

            if (kind is "m3u")
            {
                context.Response.ContentLength = FileTransferSize;
            }

            await context.Response.Body.WriteAsync(BinaryContent.AsMemory(0, FileTransferSize / 2), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await finish.WaitAsync(context.RequestAborted);
            await context.Response.Body.WriteAsync(BinaryContent.AsMemory(FileTransferSize / 2, FileTransferSize / 2), context.RequestAborted);
        });
        application.MapGet("/player_api.php", async (HttpContext context) =>
        {
            var request = context.Request;
            var user = request.Query["username"].ToString();
            var action = request.Query["action"].ToString();
            var title = request.Query[action is "get_series_info" ? "series_id" : "vod_id"].ToString();
            var validCredentials = request.Query["username"].ToString() is "user" && request.Query["password"].ToString() is "password";

            if (user is "first" or "second" && request.Query["password"].ToString() is "password" && action is "get_vod_info" or "get_series_info")
            {
                if (title is "6")
                {
                    metadataStarted.TrySetResult();
                    await releaseMetadata.Task.WaitAsync(context.RequestAborted);
                }

                if (title is "5")
                {
                    context.Response.Headers.CacheControl = "no-store";
                }

                if (title is "7")
                {
                    context.Response.Headers.CacheControl = "max-age=1";
                }

                var sequence = Interlocked.Increment(ref metadataReads);
                var plot = title is "5" or "6" or "7" ? "" : new string('a', 190_000);
                var name = action is "get_series_info" && title is not "6" ? $"Series {title}" : null;

                return Results.Json(new { info = new { user, action, id = title, sequence, plot, name }, movie_data = action is "get_vod_info" ? new { name = $"Movie {title}" } : null });
            }

            if (validCredentials && request.Query["action"].ToString() is "get_vod_info")
            {
                var movie = request.Query["vod_id"].ToString();
                movieRequests.Enqueue((movie, Stopwatch.GetTimestamp()));

                if (movie is "101")
                {
                    await releaseMovieDetails.Task.WaitAsync(context.RequestAborted);
                }

                if (movie is "429")
                {
                    context.Response.Headers.RetryAfter = "2";

                    return Results.Text("Rate limited", statusCode: 429);
                }

                if (movie is "430")
                {
                    return Results.Text("Rate limited", statusCode: 429);
                }

                return Results.Json(new { movie_data = new { stream_id = movie }, info = new { name = "Movie " + movie, movie_image = $"{request.Scheme}://{request.Host}/images/movie" } });
            }

            if (validCredentials && action is "get_series_info" && title is "940")
            {
                var episodes = new Dictionary<string, object> { ["2"] = new[] { new { id = "771", episode_num = 4, title = "The Return" } } };

                return Results.Json(new { info = new { name = "Example Series", cover = $"{request.Scheme}://{request.Host}/images/series" }, episodes });
            }

            var auth = validCredentials && request.Query.ContainsKey("action") is false ? 1 : 0;

            return Results.Json(new { user_info = new { auth } });
        });
        application.MapGet("/movie/user/password/1.ts", async context =>
        {
            context.Response.ContentType = "video/mp2t";

            if (context.Request.Headers.Range.ToString() is "bytes=10-19")
            {
                context.Response.StatusCode = 206;
                context.Response.Headers.ContentRange = "bytes 10-19/200000";
                context.Response.Headers.AcceptRanges = "bytes";
                context.Response.ContentLength = 10;
                await context.Response.Body.WriteAsync(BinaryContent.AsMemory(10, 10), context.RequestAborted);

                return;
            }

            context.Response.ContentLength = BinaryContent.Length;
            await context.Response.Body.WriteAsync(BinaryContent, context.RequestAborted);
        });
        application.MapGet("/movie/user/password/slow.ts", async context =>
        {
            try
            {
                context.Response.ContentType = "video/mp2t";
                await context.Response.Body.WriteAsync(BinaryContent.AsMemory(0, 65536), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
            }
            finally
            {
                streamStopped.TrySetResult();
            }
        });
        application.MapGet("/live/user/password/133548.ts", KeepStreamOpenAsync);
        application.MapGet("/live/user/password/133549.ts", KeepStreamOpenAsync);
        application.MapGet("/live/user/password/133550.ts", KeepStreamOpenAsync);
        application.MapGet("/channel-logo/{kind}", (HttpContext context, string kind) =>
        {
            logoRequests.AddOrUpdate(kind, 1, (_, count) => count + 1);
            context.Response.Headers.CacheControl = "no-store";

            return kind is "missing" ? Results.NotFound() : Results.Text("""<svg xmlns="http://www.w3.org/2000/svg" width="32" height="32"><rect width="32" height="32" fill="#287480"/></svg>""", "image/svg+xml");
        });
        application.MapGet("/images/{kind}", () => Results.Text("""<svg xmlns="http://www.w3.org/2000/svg" width="64" height="96"><rect width="64" height="96" fill="#287480"/></svg>""", "image/svg+xml"));
        application.MapGet("/movie/user/password/8800.ts", context =>
        {
            context.Response.Headers.ContentDisposition = "attachment; filename=movie.ts";
            context.Response.ContentLength = BinaryContent.Length;

            return KeepStreamOpenAsync(context);
        });
        application.MapGet("/series/user/password/771.ts", KeepStreamOpenAsync);
        application.MapGet("/timeshift/user/password/60/2026-12-14:10-23/133548.ts", KeepStreamOpenAsync);
        await application.StartAsync();
        baseUrl = application.Urls.Single();
        client = new ChromeContentClient();
    }

    private static async Task KeepStreamOpenAsync(HttpContext context)
    {
        context.Response.ContentType = "video/mp2t";
        await context.Response.Body.WriteAsync(BinaryContent.AsMemory(0, 65536), context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
        await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
    }

    [Test]
    public async Task Dashboard_DrawsNamesAndProgrammeFromLocalPlaylistAndCachedMetadata()
    {
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var proxyUrl = $"http://127.0.0.1:{((IPEndPoint)portReservation.LocalEndpoint).Port}";
        portReservation.Stop();
        var directory = Directory.CreateTempSubdirectory("m3uproxy-stream-titles-");
        var primary = new Uri(baseUrl);
        var addressWithoutPort = new UriBuilder(primary) { Port = -1 }.Uri.GetLeftPart(UriPartial.Authority);
        var backup = new UriBuilder(primary) { Host = "localhost" }.Uri.GetLeftPart(UriPartial.Authority);
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(1));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Example.m3u"), $"""
            #EXTM3U
            #EXTINF:-1 tvg-id="box-set" tvg-name="Alternate" tvg-logo="{baseUrl}/channel-logo/box-set",N1 Play Box Set FHD SE
            {addressWithoutPort}/user/password/133548
            #EXTINF:-1 tvg-id="mirror" tvg-logo="{baseUrl}/channel-logo/missing",Mirror Channel
            {backup}/live/user/password/133549.ts
            #EXTINF:-1 tvg-id="guide-only" tvg-logo="{baseUrl}/channel-logo/private?username=user&amp;password=password",Guide Only Channel
            {addressWithoutPort}/user/password/133550
            #EXTINF:-1,Wrong channel from an unrelated account
            http://other.example/live/stranger/otherpass/133548.ts
            """);
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "Example.xmltv"), $"""
            <?xml version="1.0"?>
            <!DOCTYPE tv SYSTEM "unused.dtd">
            <tv>
                <channel id="box-set"><display-name>Box Set</display-name><icon src="{baseUrl}/channel-logo/unused"/></channel>
                <channel id="mirror"><display-name>Mirror Channel</display-name><icon src="{baseUrl}/channel-logo/mirror-guide"/></channel>
                <channel id="guide-only"><display-name>Guide Only Channel</display-name><icon src="{baseUrl}/channel-logo/guide-only"/></channel>
                <programme start="{GuideTime(now.AddMinutes(-60))}" stop="{GuideTime(now.AddMinutes(-30))}" channel="box-set"><title>Previous programme</title></programme>
                <programme start="{GuideTime(now.AddMinutes(-30))}" stop="{GuideTime(now.AddMinutes(30))}" channel="box-set"><title>Home Alone &amp; Friends</title></programme>
                <programme start="{GuideTime(now.AddMinutes(30))}" stop="{GuideTime(now.AddMinutes(60))}" channel="box-set"><title>Next programme</title></programme>
            </tv>
            """);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Browser:Channel"] = "custom",
            ["Browser:ExecutablePath"] = FindChromeExecutablePath(),
            ["Playlists:0:Name"] = "Example",
            ["Playlists:0:ServerUrl"] = baseUrl,
            ["Playlists:0:BackupServerUrls:0"] = backup,
            ["Playlists:0:LogoUrl"] = baseUrl + "/channel-logo/playlist-logo",
            ["Playlists:0:Username"] = "user",
            ["Playlists:0:Password"] = "password",
            ["Playlists:0:Folder"] = directory.FullName,
            ["Proxy:ListenUrl"] = proxyUrl,
            ["Proxy:PublicBaseUrl"] = proxyUrl,
            ["Proxy:ServeDownloadedFiles"] = "false"
        }).Build();
        using var logging = LoggerFactory.Create(builder => builder.ClearProviders());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var proxy = ProxyMode.RunAsync(configuration, cancellation.Token, logging, interactive: false);
        using var http = new HttpClient();

        try
        {
            while (true)
            {
                try
                {
                    await http.GetStringAsync(proxyUrl, cancellation.Token);
                    break;
                }
                catch (HttpRequestException) when (proxy.IsCompleted is false)
                {
                    await Task.Delay(20, cancellation.Token);
                }
            }

            var api = proxyUrl + "/player_api.php?username=user&password=password";
            await http.GetStringAsync(api + "&action=get_vod_info&vod_id=8800", cancellation.Token);
            await http.GetStringAsync(api + "&action=get_series_info&series_id=940", cancellation.Token);
            var movieLookups = movieRequests.Count(request => request.Movie is "8800");
            using var live = await OpenStreamAsync("/live/user/password/133548.ts");
            using var mirror = await OpenStreamAsync("/live/user/password/133549.ts");
            using var guideOnly = await OpenStreamAsync("/live/user/password/133550.ts");
            using var film = await OpenStreamAsync("/movie/user/password/8800.ts");
            using var series = await OpenStreamAsync("/series/user/password/771.ts");
            using var catchUp = await OpenStreamAsync("/timeshift/user/password/60/2026-12-14:10-23/133548.ts");

            await using var browser = await Puppeteer.LaunchAsync(new BrowserOptions().CreateLaunchOptions());
            await using var page = await browser.NewPageAsync();
            await page.GoToAsync(proxyUrl);
            await using var transferChart = await page.WaitForFunctionAsync("""
                () => {
                    const peak = document.querySelector('[data-transfer-peak]');
                    const canvas = document.querySelector('[data-transfer-line]');
                    return /[1-9]/.test(peak?.textContent) && canvas?.getContext('2d').strokeStyle !== '#000000';
                }
                """, new WaitForFunctionOptions { Timeout = 10000 });
            await using var dashboardTitles = await page.WaitForFunctionAsync("""
                () => {
                    const rows = Array.from(document.querySelectorAll('[data-stream-rows] tr'), row => row.textContent);
                    return rows.some(row => row.includes('N1 Play Box Set FHD SE') && row.includes('Home Alone & Friends') && row.includes('Live'))
                        && rows.some(row => row.includes('Mirror Channel') && row.includes('Live'))
                        && rows.some(row => row.includes('Movie 8800'))
                        && rows.some(row => row.includes('Example Series') && row.includes('S02E04 · The Return'))
                        && rows.some(row => row.includes('N1 Play Box Set FHD SE') && row.includes('Catch-up') && !row.includes('Home Alone & Friends'));
                }
                """, new WaitForFunctionOptions { Timeout = 15000 });
            await using var dashboardTransfer = await page.WaitForFunctionAsync("""
                total => {
                    const rows = [...document.querySelectorAll('[data-stream-rows] tr')];
                    const movie = rows.find(row => row.textContent.includes('Movie 8800'));
                    const series = rows.find(row => row.textContent.includes('Example Series'));
                    const meter = movie?.querySelector('.stream-transfer progress');
                    return movie?.cells[2].textContent.includes('Download') && meter?.max === total && meter.value > 0
                        && series?.querySelector('.stream-transfer progress')?.hidden === true;
                }
                """, new WaitForFunctionOptions { Timeout = 10000 }, BinaryContent.Length);
            await using var loadedLogos = await page.WaitForFunctionAsync("""
                () => {
                    const rows = [...document.querySelectorAll('[data-stream-rows] tr')];
                    const logo = (title, ending) => rows.some(row => {
                        const image = row.querySelector('.stream-logo[data-loaded]');
                        return row.textContent.includes(title) && image?.src.endsWith(ending) && image.naturalWidth > 0;
                    });
                    return logo('N1 Play Box Set FHD SE', '/box-set') && logo('Mirror Channel', '/mirror-guide')
                        && logo('Guide Only Channel', '/guide-only')
                        && logo('Movie 8800', '/images/movie') && logo('Example Series', '/images/series')
                        && [...document.querySelectorAll('.stream-thumbnail[data-loaded]')].every(image =>
                            image.offsetWidth === image.offsetHeight && image.offsetWidth === document.querySelector('.stream-logo[data-loaded]').offsetWidth);
                }
                """, new WaitForFunctionOptions { Timeout = 10000 });
            Assert.That(logoRequests.ContainsKey("unused"), Is.False);
            Assert.That(logoRequests.ContainsKey("private"), Is.False);
            var fallbackLoads = logoRequests["mirror-guide"];
            var elapsed = await page.EvaluateExpressionAsync<string>("Array.from(document.querySelectorAll('[data-stream-rows] tr')).find(row => row.textContent.includes('Mirror Channel')).lastElementChild.textContent");
            await using var refreshed = await page.WaitForFunctionAsync("""
                previous => Array.from(document.querySelectorAll('[data-stream-rows] tr'))
                    .some(row => row.textContent.includes('Mirror Channel') && row.lastElementChild.textContent !== previous)
                """, new WaitForFunctionOptions { Timeout = 6000 }, elapsed);
            Assert.That(logoRequests["mirror-guide"], Is.EqualTo(fallbackLoads));
            Assert.That(movieRequests.Count(request => request.Movie is "8800"), Is.EqualTo(movieLookups));
            await page.GoToAsync(proxyUrl + "/?section=playlists");
            await using var readonlyLogo = await page.WaitForSelectorAsync("[data-running-source]:not([open]) .playlist-logo img[data-loaded]", new WaitForSelectorOptions { Visible = true, Timeout = 10000 });
        }
        finally
        {
            await cancellation.CancelAsync();
            await proxy.WaitAsync(TimeSpan.FromSeconds(10));
            directory.Delete(recursive: true);
        }

        Task<HttpResponseMessage> OpenStreamAsync(string path) => http.GetAsync(proxyUrl + path, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);

        static string GuideTime(DateTimeOffset date) => date.ToString("yyyyMMddHHmmss zzz", System.Globalization.CultureInfo.InvariantCulture).Remove(18, 1);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ProxyMode_PacesMovieDetailsAndPausesAfterRateLimit(bool cacheEnabled)
    {
        movieRequests.Clear();
        releaseMovieDetails = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var proxyUrl = $"http://127.0.0.1:{((IPEndPoint)portReservation.LocalEndpoint).Port}";
        portReservation.Stop();
        var settings = new Dictionary<string, string?>
        {
            ["Browser:Channel"] = "custom",
            ["Browser:ExecutablePath"] = FindChromeExecutablePath(),
            ["Playlists:0:Name"] = "NXT",
            ["Playlists:0:ServerUrl"] = baseUrl,
            ["Playlists:0:Username"] = "user",
            ["Playlists:0:Password"] = "password",
            ["Playlists:0:VodInfoIntervalMilliseconds"] = "200",
            ["Playlists:0:VodInfoCooldownSeconds"] = "60",
            ["Proxy:ListenUrl"] = proxyUrl,
            ["Proxy:PublicBaseUrl"] = proxyUrl,
            ["Proxy:MetadataCache:Enabled"] = cacheEnabled.ToString()
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var logging = LoggerFactory.Create(builder => builder.ClearProviders());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var proxyTask = ProxyMode.RunAsync(configuration, cancellation.Token, logging, interactive: false);
        using var http = new HttpClient();

        try
        {
            while (true)
            {
                try
                {
                    await GetStatusAsync();
                    break;
                }
                catch (HttpRequestException) when (proxyTask.IsCompleted is false)
                {
                    await Task.Delay(20, cancellation.Token);
                }
            }

            var first = http.GetStringAsync(MovieUrl("101"), cancellation.Token);

            while (movieRequests.IsEmpty)
            {
                await Task.Delay(20, cancellation.Token);
            }

            var sameMovie = http.GetStringAsync(MovieUrl("101"), cancellation.Token);
            using var queuedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            var abandoned = http.GetStringAsync(MovieUrl("102"), queuedCancellation.Token);

            while ((await GetStatusAsync()).GetProperty("queued").GetInt32() is 0)
            {
                await Task.Delay(20, cancellation.Token);
            }

            await queuedCancellation.CancelAsync();
            Assert.That(async () => await abandoned, Throws.InstanceOf<OperationCanceledException>());

            while ((await GetStatusAsync()).GetProperty("queued").GetInt32() > 0)
            {
                await Task.Delay(20, cancellation.Token);
            }

            var nextMovie = http.GetStringAsync(MovieUrl("103"), cancellation.Token);
            releaseMovieDetails.TrySetResult();
            var firstBody = await first;
            Assert.That(await sameMovie, Is.EqualTo(firstBody));
            Assert.That(await nextMovie, Does.Contain("Movie 103"));
            var calls = movieRequests.ToArray();
            Assert.That(calls.Select(call => call.Movie), Is.EqualTo(new[] { "101", "103" }));
            Assert.That(Stopwatch.GetElapsedTime(calls[0].Started, calls[1].Started).TotalMilliseconds, Is.GreaterThanOrEqualTo(190));

            using var limited = await http.GetAsync(MovieUrl("429"), cancellation.Token);
            Assert.That(limited.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(limited.Headers.RetryAfter?.Delta, Is.EqualTo(TimeSpan.FromSeconds(2)));
            using var paused = await http.GetAsync(MovieUrl("104"), cancellation.Token);
            Assert.That(paused.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            using var repeat = await http.GetAsync(MovieUrl("101"), cancellation.Token);
            Assert.That(repeat.StatusCode, Is.EqualTo(cacheEnabled ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests));
            var status = await GetStatusAsync();
            Assert.That(status.GetProperty("requestsLastMinute").GetInt32(), Is.EqualTo(3));
            Assert.That(status.GetProperty("upstreamRateLimits").GetInt32(), Is.EqualTo(1));
            Assert.That(status.GetProperty("lastRetryAfter").GetString(), Is.EqualTo("2"));

            while ((await GetStatusAsync()).GetProperty("cooldownSeconds").GetInt32() > 0)
            {
                await Task.Delay(20, cancellation.Token);
            }

            Assert.That(await http.GetStringAsync(MovieUrl("104"), cancellation.Token), Does.Contain("Movie 104"));
            using var noRetryAfter = await http.GetAsync(MovieUrl("430"), cancellation.Token);
            Assert.That(noRetryAfter.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(noRetryAfter.Headers.RetryAfter?.Delta, Is.EqualTo(TimeSpan.FromSeconds(60)));
            using var playback = await http.GetAsync(proxyUrl + "/movie/user/password/1.ts", cancellation.Token);
            Assert.That(playback.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        finally
        {
            releaseMovieDetails.TrySetResult();
            await cancellation.CancelAsync();
            await proxyTask.WaitAsync(TimeSpan.FromSeconds(10));
        }

        string MovieUrl(string movie) => $"{proxyUrl}/player_api.php?username=user&password=password&action=get_vod_info&vod_id={movie}";

        async Task<JsonElement> GetStatusAsync()
        {
            using var response = JsonDocument.Parse(await http.GetStringAsync(proxyUrl + "/_dashboard/status", cancellation.Token));

            return response.RootElement.GetProperty("vodInfo")[0].Clone();
        }
    }

    [Test]
    public async Task ProxyMode_CachesAndClearsMovieAndSeriesAcrossPlaylists()
    {
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var proxyUrl = $"http://127.0.0.1:{((IPEndPoint)portReservation.LocalEndpoint).Port}";
        portReservation.Stop();
        var settings = new Dictionary<string, string?>
        {
            ["Browser:Channel"] = "custom",
            ["Browser:ExecutablePath"] = FindChromeExecutablePath(),
            ["Playlists:0:Name"] = "First",
            ["Playlists:0:ServerUrl"] = baseUrl,
            ["Playlists:0:Username"] = "first",
            ["Playlists:0:Password"] = "password",
            ["Playlists:1:Name"] = "Second",
            ["Playlists:1:ServerUrl"] = baseUrl,
            ["Playlists:1:Username"] = "second",
            ["Playlists:1:Password"] = "password",
            ["Proxy:ListenUrl"] = proxyUrl,
            ["Proxy:PublicBaseUrl"] = proxyUrl,
            ["Proxy:MetadataCache:MaxSizeMiB"] = "1"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var logging = LoggerFactory.Create(builder => builder.ClearProviders());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var proxyTask = ProxyMode.RunAsync(configuration, cancellation.Token, logging, interactive: false);
        using var http = new HttpClient();

        try
        {
            while (true)
            {
                try
                {
                    using var snapshot = JsonDocument.Parse(await http.GetStringAsync(proxyUrl + "/_dashboard/status", cancellation.Token));
                    Assert.That(snapshot.RootElement.GetProperty("vodInfo").GetArrayLength(), Is.Zero);
                    break;
                }
                catch (HttpRequestException) when (proxyTask.IsCompleted is false)
                {
                    await Task.Delay(20, cancellation.Token);
                }
            }

            var movie = await GetDetailsAsync("first", "vod");
            var series = await GetDetailsAsync("first", "series");
            Assert.That(series.GetProperty("action").GetString(), Is.EqualTo("get_series_info"));
            Assert.That(await GetSequenceAsync("first", "series"), Is.EqualTo(series.GetProperty("sequence").GetInt32()));
            Assert.That(await GetSequenceAsync("first", "vod"), Is.EqualTo(movie.GetProperty("sequence").GetInt32()));
            var otherPlaylist = await GetDetailsAsync("second", "vod");
            Assert.That(otherPlaylist.GetProperty("user").GetString(), Is.EqualTo("second"));
            using var trafficSnapshot = JsonDocument.Parse(await http.GetStringAsync(proxyUrl + "/_dashboard/status", cancellation.Token));
            var history = trafficSnapshot.RootElement.GetProperty("traffic").GetProperty("history").EnumerateArray().ToArray();
            Assert.That(history.Sum(bucket => bucket.GetProperty("responses").GetInt64()), Is.EqualTo(5));
            Assert.That(history.Sum(bucket => bucket.GetProperty("cacheHits").GetInt64()), Is.EqualTo(2));
            const string entriesPath = "/_settings/proxy/metadata-cache/entries";
            using var cachedMovies = JsonDocument.Parse(await http.GetStringAsync(proxyUrl + entriesPath, cancellation.Token));
            var cachedPlaylists = cachedMovies.RootElement.GetProperty("items").EnumerateArray().Select(item => (item.GetProperty("title").GetString(), item.GetProperty("playlist").GetString())).ToArray();
            Assert.That(cachedPlaylists, Is.EqualTo(new[] { ("Movie 1", "Second"), ("Movie 1", "First") }));
            Assert.That(await GetSequenceAsync("first", "vod"), Is.EqualTo(movie.GetProperty("sequence").GetInt32()));
            Assert.That(await GetSequenceAsync("first", "series"), Is.Not.EqualTo(series.GetProperty("sequence").GetInt32()));
            var noStore = await GetSequenceAsync("first", "series", "5");
            Assert.That(await GetSequenceAsync("first", "series", "5"), Is.Not.EqualTo(noStore));

            var storedMovie = await GetSequenceAsync("first", "vod");
            var storedSeries = await GetSequenceAsync("first", "series");
            using var rejected = await http.PostAsync(proxyUrl + "/_settings/proxy/metadata-cache/clear", null, cancellation.Token);
            Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await GetSequenceAsync("first", "vod"), Is.EqualTo(storedMovie));

            var inFlight = GetSequenceAsync("first", "series", "6");
            await metadataStarted.Task.WaitAsync(cancellation.Token);
            await using var browser = await Puppeteer.LaunchAsync(new BrowserOptions().CreateLaunchOptions());
            await using var page = await browser.NewPageAsync();
            await page.GoToAsync(proxyUrl + "/?section=proxy");
            await using var filled = await page.WaitForFunctionAsync("() => document.querySelector('#metadata-cache-usage').value > 0", new WaitForFunctionOptions { Timeout = 10000 });
            Assert.That(await page.EvaluateExpressionAsync<string>("document.querySelector('[data-cache-entries]').textContent"), Is.EqualTo("1 / 1"));
            Assert.That(await page.EvaluateExpressionAsync<string>("document.querySelector('[data-cache-oldest]').textContent"), Does.EndWith(" s"));
            var status = await GetCacheStatusAsync();
            Assert.That(status.GetProperty("usedBytes").GetInt64(), Is.InRange(760_000L, 800_000L));
            Assert.That(status.GetProperty("limitBytes").GetInt64(), Is.EqualTo(1024L * 1024));
            Assert.That(status.GetProperty("oldestAgeSeconds").GetInt64(), Is.GreaterThanOrEqualTo(status.GetProperty("newestAgeSeconds").GetInt64()));
            await page.ClickAsync("[data-metadata-cache-entries] > summary");
            await using var catalog = await page.WaitForSelectorAsync(".metadata-cache-table tbody tr", new WaitForSelectorOptions { Visible = true, Timeout = 10000 });
            var titles = await page.EvaluateExpressionAsync<string[]>("Array.from(document.querySelectorAll('.metadata-cache-table tbody tr'), row => Array.from(row.cells).slice(0, 3).map(cell => cell.textContent).join(' / '))");
            Assert.That(titles, Is.EquivalentTo(new[] { "Movie 1 / Movie / First", "Series 1 / Series / First" }));

            await page.ClickAsync("[data-clear-metadata-cache]");
            await using var cleared = await page.WaitForSelectorAsync(".metadata-cache-actions [data-state=success]", new WaitForSelectorOptions { Timeout = 10000 });
            await using var empty = await page.WaitForFunctionAsync("() => document.querySelector('#metadata-cache-usage').value === 0", new WaitForFunctionOptions { Timeout = 10000 });
            Assert.That(await page.EvaluateExpressionAsync<string>("document.querySelector('[data-cache-oldest]').textContent"), Is.EqualTo("–"));
            await using var emptyCatalog = await page.WaitForFunctionAsync("() => document.querySelector('[data-cache-list-status]').textContent === 'The cache is empty.'", new WaitForFunctionOptions { Timeout = 10000 });

            var beforeExpiry = await GetSequenceAsync("first", "series", "7");
            Assert.That((await GetCacheStatusAsync()).GetProperty("seriesEntries").GetInt32(), Is.EqualTo(1));
            await Task.Delay(TimeSpan.FromMilliseconds(1100), cancellation.Token);
            var expired = await GetCacheStatusAsync();
            Assert.That(expired.GetProperty("usedBytes").GetInt64(), Is.Zero);
            Assert.That(expired.GetProperty("seriesEntries").GetInt32(), Is.Zero);
            Assert.That(expired.GetProperty("oldestAgeSeconds").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(await GetSequenceAsync("first", "series", "7"), Is.Not.EqualTo(beforeExpiry));

            releaseMetadata.TrySetResult();
            var oldSequence = await inFlight;
            Assert.That(await GetSequenceAsync("first", "series", "6"), Is.Not.EqualTo(oldSequence));
            Assert.That(await GetSequenceAsync("first", "vod"), Is.Not.EqualTo(storedMovie));
            Assert.That(await GetSequenceAsync("first", "series"), Is.Not.EqualTo(storedSeries));
            await page.ClickAsync("[data-cache-refresh]");
            await using var unnamed = await page.WaitForFunctionAsync("() => Array.from(document.querySelectorAll('.metadata-cache-table tbody tr')).some(row => row.cells[0].textContent === 'ID 6')", new WaitForFunctionOptions { Timeout = 10000 });

            await page.GoToAsync(proxyUrl + "/?section=playlists");
            const string runningPlaylist = "details[data-running-source='0']";
            Assert.That(await page.EvaluateExpressionAsync<bool>($"document.querySelector(\"{runningPlaylist}\").open"), Is.False);
            await page.ClickAsync(runningPlaylist + " > summary");
            Assert.That(await page.EvaluateExpressionAsync<bool>($"document.querySelector(\"{runningPlaylist}\").open"), Is.True);
            Assert.That(await page.EvaluateExpressionAsync<bool>("document.querySelector(\"details[data-running-source='1']\").open"), Is.False);
        }
        finally
        {
            releaseMetadata.TrySetResult();
            await cancellation.CancelAsync();
            await proxyTask.WaitAsync(TimeSpan.FromSeconds(10));
        }

        async Task<JsonElement> GetDetailsAsync(string user, string kind, string title = "1")
        {
            var endpoint = $"{proxyUrl}/player_api.php?username={user}&password=password&action=get_{kind}_info&{kind}_id={title}";
            using var response = JsonDocument.Parse(await http.GetStringAsync(endpoint, cancellation.Token));

            return response.RootElement.GetProperty("info").Clone();
        }

        async Task<int> GetSequenceAsync(string user, string kind, string title = "1") => (await GetDetailsAsync(user, kind, title)).GetProperty("sequence").GetInt32();

        async Task<JsonElement> GetCacheStatusAsync()
        {
            using var response = JsonDocument.Parse(await http.GetStringAsync(proxyUrl + "/_settings/proxy/metadata-cache/status", cancellation.Token));

            return response.RootElement.Clone();
        }
    }

    [Test]
    public async Task ProxyMode_FailsOverToBackupAndChecksBothAddresses()
    {
        var primaryFailed = false;
        var backupRequests = new ConcurrentQueue<string>();
        await using var primary = CreateUpstream();
        await using var backup = CreateUpstream();
        primary.MapGet("/{**path}", (HttpContext context) =>
        {
            if (Volatile.Read(ref primaryFailed))
            {
                return Results.StatusCode(503);
            }

            if (context.Request.Query["action"].ToString() is "get_series_info")
            {
                context.Response.Headers.RetryAfter = "60";

                return Results.StatusCode(429);
            }

            return Results.Json(new { user_info = new { auth = 1 } });
        });
        backup.MapGet("/{**path}", (HttpRequest request) =>
        {
            var path = request.Path.Value ?? "";
            var action = request.Query["action"].ToString();
            backupRequests.Enqueue(path);
            var mirrorUrl = backup.Urls.Single();

            return (path, action) switch
            {
                ("/get.php", _) => Results.Text($"#EXTM3U\n#EXTINF:-1,Mirror film\n{mirrorUrl}/movie/user/password/1.ts\n"),
                ("/xmltv.php", _) => Results.Text("<tv generator-info-name=\"Mirror\"/>", "application/xml"),
                ("/player_api.php", "get_vod_info") => Results.Json(new { info = new { name = "Mirror film", cover = mirrorUrl + "/cover.jpg" } }),
                ("/player_api.php", _) => Results.Json(new { user_info = new { auth = 1 } }),
                ("/movie/user/password/1.ts", _) => Results.File(BinaryContent, "video/mp2t", enableRangeProcessing: true),
                ("/live/user/password/1.m3u8", _) => Results.Text($"#EXTM3U\n{mirrorUrl}/live/user/password/2.ts\n", "application/vnd.apple.mpegurl"),
                _ => Results.NotFound()
            };
        });
        await primary.StartAsync();
        await backup.StartAsync();
        var primaryUrl = primary.Urls.Single();
        var backupUrl = backup.Urls.Single();
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var proxyUrl = $"http://127.0.0.1:{((IPEndPoint)portReservation.LocalEndpoint).Port}";
        portReservation.Stop();
        var directory = Directory.CreateTempSubdirectory("m3uproxy-backup-");
        var configPath = Path.Combine(directory.FullName, "appsettings.json");
        var configuration = new
        {
            proxy = new { listenUrl = proxyUrl, publicBaseUrl = proxyUrl },
            playlists = new[] { new { name = "Mirrored", serverUrl = primaryUrl, backupServerUrls = new[] { backupUrl }, username = "user", password = "password", folder = directory.FullName } }
        };
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(configuration));
        using var settings = (ConfigurationRoot)ApplicationConfiguration.Load(configPath);
        using var logging = LoggerFactory.Create(builder => builder.ClearProviders());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var http = new HttpClient();
        var proxy = ProxyMode.RunAsync(settings, timeout.Token, logging, interactive: false, configurationPath: configPath);

        try
        {
            while (true)
            {
                try
                {
                    await http.GetStringAsync(proxyUrl, timeout.Token);
                    break;
                }
                catch (HttpRequestException) when (proxy.IsCompleted is false)
                {
                    await Task.Delay(20, timeout.Token);
                }
            }

            const string credentials = "username=user&password=password";
            using var limited = await http.GetAsync($"{proxyUrl}/player_api.php?{credentials}&action=get_series_info&series_id=1", timeout.Token);
            Assert.That(limited.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(limited.Headers.RetryAfter?.Delta, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(backupRequests, Is.Empty);

            Volatile.Write(ref primaryFailed, true);
            var playlist = await http.GetStringAsync($"{proxyUrl}/get.php?{credentials}", timeout.Token);
            Assert.That(playlist, Does.Contain($"{proxyUrl}/movie/user/password/1.ts").And.Not.Contain(backupUrl));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(directory.FullName, "Mirrored.m3u"), timeout.Token), Does.Contain(backupUrl));
            Assert.That(await http.GetStringAsync($"{proxyUrl}/xmltv.php?{credentials}", timeout.Token), Does.Contain("Mirror"));

            var movieUrl = $"{proxyUrl}/player_api.php?{credentials}&action=get_vod_info&vod_id=1";
            Assert.That(await http.GetStringAsync(movieUrl, timeout.Token), Does.Contain("Mirror film").And.Contain(backupUrl + "/cover.jpg"));
            await http.GetStringAsync(movieUrl, timeout.Token);
            Assert.That(backupRequests.Count(path => path is "/player_api.php"), Is.EqualTo(1));

            using var range = new HttpRequestMessage(HttpMethod.Get, proxyUrl + "/movie/user/password/1.ts");
            range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(10, 19);
            using var playback = await http.SendAsync(range, timeout.Token);
            Assert.That(playback.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
            Assert.That(await playback.Content.ReadAsByteArrayAsync(timeout.Token), Is.EqualTo(BinaryContent[10..20]));
            Assert.That(await http.GetStringAsync(proxyUrl + "/live/user/password/1.m3u8", timeout.Token), Does.Contain(proxyUrl + "/live/user/password/2.ts").And.Not.Contain(backupUrl));

            await using var browser = await Puppeteer.LaunchAsync(new BrowserOptions().CreateLaunchOptions());
            await using var page = await browser.NewPageAsync();
            await page.GoToAsync(proxyUrl + "/?section=playlists");
            await using var summary = await page.WaitForSelectorAsync("[data-fields] .playlist-header", new WaitForSelectorOptions { Visible = true, Timeout = 10000 });
            await summary.ClickAsync();
            await page.ClickAsync("[data-fields] [data-check-all-servers]");
            await using var checks = await page.WaitForFunctionAsync("""
                () => {
                    const results = [...document.querySelectorAll('[data-fields] [data-server-checks] [role=status]')];
                    return results.length === 2 && results[0].textContent.includes('HTTP 503') && results[1].textContent.startsWith('Online');
                }
                """, new WaitForFunctionOptions { Timeout = 10000 });

            await page.ClickAsync(".backup-server-fields > button");
            const string secondInput = ".backup-server-row:last-child input";
            await page.TypeAsync(secondInput, "https://second-backup.example");
            await page.ClickAsync(".backup-server-row:last-child .backup-server-order button:first-child");
            Assert.That(await page.EvaluateExpressionAsync<bool>("document.querySelector('[data-fields] .playlist-logo').childElementCount === 0"), Is.True);
            var logoUrl = baseUrl + "/channel-logo/playlist-logo";
            await page.TypeAsync("[data-playlist-logo-input]", logoUrl);
            await page.ClickAsync("[data-fields] .playlist-header");
            await using var preview = await page.WaitForSelectorAsync("[data-fields] details:not([open]) .playlist-logo img[data-loaded]", new WaitForSelectorOptions { Visible = true, Timeout = 10000 });
            await page.ClickAsync("[data-settings-editor=playlists] button[type=submit]");
            await using var saved = await page.WaitForSelectorAsync("[data-editor-status][data-state=success]", new WaitForSelectorOptions { Timeout = 10000 });
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(configPath, timeout.Token));
            var backupUrls = document.RootElement.GetProperty("playlists")[0].GetProperty("backupServerUrls").EnumerateArray().Select(value => value.GetString()).ToArray();
            Assert.That(backupUrls, Is.EqualTo(new[] { "https://second-backup.example", backupUrl }));
            Assert.That(document.RootElement.GetProperty("playlists")[0].GetProperty("logoUrl").GetString(), Is.EqualTo(logoUrl));

            var png = await page.EvaluateExpressionAsync<string>("document.createElement('canvas').toDataURL('image/png').split(',')[1]");
            var pngBytes = Convert.FromBase64String(png);
            var pngPath = Path.Combine(directory.FullName, "selected-logo.png");
            await File.WriteAllBytesAsync(pngPath, pngBytes, timeout.Token);
            await page.ClickAsync("[data-fields] .playlist-header");
            await using var upload = await page.WaitForSelectorAsync("[data-playlist-logo-file]", new WaitForSelectorOptions { Visible = true, Timeout = 10000 });
            await upload.UploadFileAsync(pngPath);
            await using var uploadPreview = await page.WaitForSelectorAsync("[data-fields] .playlist-logo img[src^='blob:'][data-loaded]", new WaitForSelectorOptions { Timeout = 10000 });
            Assert.That(Directory.Exists(Path.Combine(directory.FullName, "logos")), Is.False);
            await page.ClickAsync("[data-settings-editor=playlists] button[type=submit]");
            await using var uploadSaved = await page.WaitForSelectorAsync("[data-editor-status][data-state=success]", new WaitForSelectorOptions { Timeout = 10000 });
            var savedText = await File.ReadAllTextAsync(configPath, timeout.Token);
            using var uploadedDocument = JsonDocument.Parse(savedText);
            var uploadedPlaylist = uploadedDocument.RootElement.GetProperty("playlists")[0];
            var storedLogo = uploadedPlaylist.GetProperty("logoFile").GetString();
            Assert.That(uploadedPlaylist.TryGetProperty("logoUrl", out _), Is.False);
            Assert.That(savedText, Does.Not.Contain(png).And.Not.Contain("$logoUpload"));
            Assert.That(await File.ReadAllBytesAsync(Path.Combine(directory.FullName, "logos", storedLogo!), timeout.Token), Is.EqualTo(pngBytes));
            using var logoResponse = await http.GetAsync($"{proxyUrl}/_playlist-logos/{storedLogo}", timeout.Token);
            Assert.That(logoResponse.Content.Headers.ContentType?.MediaType, Is.EqualTo("image/png"));
            Assert.That(await logoResponse.Content.ReadAsByteArrayAsync(timeout.Token), Is.EqualTo(pngBytes));

            await page.ClickAsync("[data-fields] [data-remove-playlist-logo]");
            Assert.That(await page.EvaluateExpressionAsync<bool>("document.querySelector('[data-fields] .playlist-logo').childElementCount === 0"), Is.True);
        }
        finally
        {
            await timeout.CancelAsync();
            await proxy.WaitAsync(TimeSpan.FromSeconds(10));
            directory.Delete(recursive: true);
        }

        static WebApplication CreateUpstream()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            return builder.Build();
        }
    }

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        if (client is not null)
        {
            await client.DisposeAsync();
        }

        if (application is not null)
        {
            await application.DisposeAsync();
        }
    }

    [Test]
    public async Task OpenAsync_StreamsBinaryContentAcrossMultipleChunks()
    {
        await using var response = await client.OpenAsync(baseUrl + "/binary");
        var content = await response.ReadAllBytesAsync();
        Assert.That(response.StatusCode, Is.EqualTo(200));
        Assert.That(response.Headers["content-length"], Is.EqualTo(BinaryContent.Length.ToString()));
        Assert.That(content, Is.EqualTo(BinaryContent));
    }

    [Test]
    public async Task OpenAsync_FollowsRedirectAndStreamsFinalResponse()
    {
        await using var response = await client.OpenAsync(baseUrl + "/redirect");
        Assert.That(response.StatusCode, Is.EqualTo(200));
        Assert.That(await response.ReadAllBytesAsync(), Is.EqualTo(BinaryContent));
    }

    [Test]
    public async Task OpenAsync_ForwardsRangeAndPreservesPartialResponseHeaders()
    {
        await using var response = await client.OpenAsync(baseUrl + "/range", new Dictionary<string, string> { ["Range"] = "bytes=10-19" });
        Assert.That(response.StatusCode, Is.EqualTo(206));
        Assert.That(response.Headers["content-range"], Is.EqualTo("bytes 10-19/200000"));
        Assert.That(await response.ReadAllBytesAsync(), Is.EqualTo(BinaryContent[10..20]));
    }

    [Test]
    public async Task OpenAsync_AppliesLocaleAndCustomHeaders()
    {
        await using var response = await client.OpenAsync(baseUrl + "/headers", new Dictionary<string, string> { ["X-Test"] = "forwarded" });
        Assert.That(Encoding.UTF8.GetString(await response.ReadAllBytesAsync()), Is.EqualTo("sv-SE|forwarded"));
    }

    [Test]
    public async Task OpenAsync_IsolatesCookiesBetweenRequests()
    {
        await using (var response = await client.OpenAsync(baseUrl + "/set-cookie"))
        {
            Assert.That(Encoding.UTF8.GetString(await response.ReadAllBytesAsync()), Does.Contain("test-cookie=private-context"));
        }

        await using var nextResponse = await client.OpenAsync(baseUrl + "/cookies");
        Assert.That(await nextResponse.ReadAllBytesAsync(), Is.Empty);
    }

    [Test]
    public async Task ReadChunkAsync_CanCancelBlockedReadAndReuseBrowser()
    {
        await using (var response = await client.OpenAsync(baseUrl + "/slow"))
        {
            Assert.That(await response.ReadChunkAsync(), Has.Length.EqualTo(65536));
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            Assert.That(async () => await response.ReadChunkAsync(cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        }

        await using var nextResponse = await client.OpenAsync(baseUrl + "/binary");
        Assert.That(await nextResponse.ReadAllBytesAsync(), Is.EqualTo(BinaryContent));
    }

    [Test]
    public async Task OpenAsync_PreservesErrorStatusAndBody()
    {
        await using var response = await client.OpenAsync(baseUrl + "/unavailable");
        Assert.That(response.StatusCode, Is.EqualTo(503));
        Assert.That(Encoding.UTF8.GetString(await response.ReadAllBytesAsync()), Is.EqualTo("Temporarily unavailable"));
    }

    [Test]
    public async Task OpenAsync_CancelsWhileWaitingForResponseHeaders()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Assert.That(async () => await client.OpenAsync(baseUrl + "/slow-headers", cancellationToken: cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        await using var response = await client.OpenAsync(baseUrl + "/binary");
        Assert.That(await response.ReadAllBytesAsync(), Is.EqualTo(BinaryContent));
    }

    [Test]
    [Platform("Win")]
    public async Task EdgeChannel_StreamsUsingInstalledMicrosoftEdge()
    {
        await using var edgeClient = new ChromeContentClient(new BrowserOptions { Channel = "msedge" });
        await using var response = await edgeClient.OpenAsync(baseUrl + "/binary");
        Assert.That(await response.ReadAllBytesAsync(), Is.EqualTo(BinaryContent));
    }

    [Test]
    public async Task Downloader_UsesExplicitExecutableAndCompletesFile()
    {
        var executablePath = FindChromeExecutablePath();
        var targetPath = Path.Combine(Path.GetTempPath(), $"puppeteer-download-{Guid.NewGuid():N}.bin");

        try
        {
            var downloader = new WebContentDownloader(new BrowserOptions { Channel = "custom", ExecutablePath = executablePath });
            await downloader.DownloadAsync(baseUrl + "/binary", targetPath);
            Assert.That(await File.ReadAllBytesAsync(targetPath), Is.EqualTo(BinaryContent));
            Assert.That(File.Exists(targetPath + ".download"), Is.False);
        }
        finally
        {
            File.Delete(targetPath);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task BrowserStartup_LogsSelectionAndResolvedExecutableOnce(bool useExecutablePath)
    {
        var executablePath = FindChromeExecutablePath();
        var logPath = Path.Combine(Path.GetTempPath(), $"browser-startup-{Guid.NewGuid():N}.log");
        var settings = new Dictionary<string, string?> { ["Logging:Console:Enabled"] = "false", ["Logging:File:Enabled"] = "true", ["Logging:File:Path"] = logPath };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var options = useExecutablePath ? new BrowserOptions { Channel = "custom", ExecutablePath = executablePath } : new BrowserOptions();

        try
        {
            using (var logging = ApplicationLogging.Create(configuration))
            {
                await using var loggedClient = new ChromeContentClient(options, logging.CreateLogger<ChromeContentClient>());

                for (var requestIndex = 0; requestIndex < 2; requestIndex++)
                {
                    await using var response = await loggedClient.OpenAsync(baseUrl + "/binary");
                    await response.ReadAllBytesAsync();
                }
            }

            var entries = await File.ReadAllLinesAsync(logPath);
            Assert.That(entries, Has.Length.EqualTo(1));
            Assert.That(entries[0], Does.Contain("[Information]"));
            Assert.That(entries[0], Does.Contain($"Browser started channel={options.Channel}"));
            Assert.That(entries[0], Does.Contain($"executable_path={executablePath}"));
            Assert.That(entries[0], Does.Contain(useExecutablePath ? "selection=executable_path" : "selection=channel"));
        }
        finally
        {
            File.Delete(logPath);
        }
    }

    [TestCase(null, "<tv></tv>")]
    [TestCase("guide.xml", "<tv generator-info-name=\"override\"></tv>")]
    public async Task ProxyMode_UsesConfiguredExecutableForUpstreamStreamsAndAutomaticRefresh(string? epgEndpoint, string expectedGuide)
    {
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();
        var proxyUrl = $"http://127.0.0.1:{port}";
        var directory = Path.Combine(Path.GetTempPath(), $"puppeteer-proxy-{Guid.NewGuid():N}");
        var epgPath = Path.Combine(directory, "Local provider.xmltv");
        var logPath = Path.Combine(directory, "proxy.log");
        var settings = new Dictionary<string, string?>
        {
            ["Browser:Channel"] = "custom",
            ["Browser:ExecutablePath"] = FindChromeExecutablePath(),
            ["Playlists:0:Name"] = "Local provider",
            ["Playlists:0:ServerUrl"] = baseUrl,
            ["Playlists:0:Username"] = "user",
            ["Playlists:0:Password"] = "password",
            ["Playlists:0:Folder"] = directory,
            ["Proxy:ListenUrl"] = proxyUrl,
            ["Proxy:PublicBaseUrl"] = proxyUrl,
            ["Logging:Console:Enabled"] = "false",
            ["Logging:File:Enabled"] = "true",
            ["Logging:File:Path"] = logPath
        };

        if (epgEndpoint is not null)
        {
            settings["Playlists:0:Epg"] = epgEndpoint;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        using var logging = ApplicationLogging.Create(configuration);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var proxyTask = ProxyMode.RunAsync(configuration, cancellation.Token, logging);

        try
        {
            using var httpClient = new HttpClient();
            HttpResponseMessage? playlistResponse = null;

            while (playlistResponse is null)
            {
                try
                {
                    playlistResponse = await httpClient.GetAsync(proxyUrl + "/get.php?username=user&password=password", cancellation.Token);
                }
                catch (HttpRequestException) when (proxyTask.IsCompleted is false)
                {
                    await Task.Delay(20, cancellation.Token);
                }
            }

            using (playlistResponse)
            {
                Assert.That(playlistResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(await playlistResponse.Content.ReadAsStringAsync(cancellation.Token), Does.Contain(proxyUrl + "/movie/user/password/1.ts"));
                Assert.That(File.Exists(Path.Combine(directory, "Local provider.m3u")), Is.True);
                Assert.That(File.Exists(epgPath), Is.False);
            }

            var guide = await httpClient.GetStringAsync(proxyUrl + "/xmltv.php?username=user&password=password", cancellation.Token);
            Assert.That(guide, Is.EqualTo(expectedGuide));
            Assert.That(await File.ReadAllTextAsync(epgPath, cancellation.Token), Is.EqualTo(expectedGuide));

            var requestsBeforeCheck = Volatile.Read(ref playlistRequests);
            using var check = new HttpRequestMessage(HttpMethod.Post, proxyUrl + "/_settings/playlists/0/check");
            check.Headers.Add("X-M3UProxy-Check", "1");
            using var checkResponse = await httpClient.SendAsync(check, cancellation.Token);
            Assert.That(checkResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await checkResponse.Content.ReadAsStringAsync(cancellation.Token), Does.Contain("Connection verified"));
            Assert.That(Volatile.Read(ref playlistRequests), Is.EqualTo(requestsBeforeCheck));
            using var logStream = File.Open(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var logReader = new StreamReader(logStream);
            var log = await logReader.ReadToEndAsync(cancellation.Token);
            Assert.That(log, Does.Contain("Xtream login source=Local provider origin=settings status=200 upstream_status=200"));
            Assert.That(log, Does.Not.Contain("password="));

            using var request = new HttpRequestMessage(HttpMethod.Get, proxyUrl + "/movie/user/password/1.ts");
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(10, 19);
            using var streamResponse = await httpClient.SendAsync(request, cancellation.Token);
            Assert.That(streamResponse.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
            Assert.That(streamResponse.Content.Headers.ContentRange!.ToString(), Is.EqualTo("bytes 10-19/200000"));
            Assert.That(await streamResponse.Content.ReadAsByteArrayAsync(cancellation.Token), Is.EqualTo(BinaryContent[10..20]));
        }
        finally
        {
            await cancellation.CancelAsync();

            try
            {
                await proxyTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }

            if (Directory.Exists(directory))
            {
                logging.Dispose();
                Directory.Delete(directory, true);
            }
        }
    }

    [TestCase("m3u", FileTransferSize)]
    [TestCase("xmltv", null)]
    public async Task SettingsFileUpdate_StreamsTransferAndShowsCurrentLocalSize(string kind, int? totalBytes)
    {
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var proxyUrl = $"http://127.0.0.1:{((IPEndPoint)portReservation.LocalEndpoint).Port}";
        portReservation.Stop();
        var directory = Directory.CreateTempSubdirectory("m3uproxy-transfer-").FullName;
        var filePath = Path.Combine(directory, $"Transfer.{kind}");
        var configPath = Path.Combine(directory, "appsettings.json");
        var logPath = Path.Combine(directory, "proxy.log");
        var now = DateTimeOffset.UtcNow;
        var newest = now.AddMinutes(5);
        var archivePath = $"{logPath}.archive-{now:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}";
        await File.WriteAllLinesAsync(archivePath,
        [
            $"{newest:O} [Warning] DotNetLab.M3UProxyApp.ScheduledDownloadRefresh Scheduled download refresh failed; existing downloaded files are retained",
            $"{newest:O} [Information] DotNetLab.M3UProxyApp.Download Download completed job=Transfer EPG bytes=1536 duration_ms=1000",
            $"{now:O} [Warning] DotNetLab.M3UProxyApp.ScheduledDownloadRefresh Scheduled download refresh failed; existing downloaded files are retained",
            $"{now:O} [Debug] Microsoft.AspNetCore.Hosting.Diagnostics Playlist request diagnostic marker",
            $"{now:O} [Error] DotNetLab.M3UProxyApp.Download Download failed job=Transfer EPG exception=HttpRequestException: The server returned HTTP 503.",
            $"{now:O} [Error] DotNetLab.M3UProxyApp.Download Download failed job=Transfer Extended EPG exception=HttpRequestException: The server returned HTTP 418.",
            $"{now:O} [Warning] DotNetLab.M3UProxyApp.ProxyRequestLogger <-- UPSTREAM GET Xtream get_vod_info source=Transfer client_ip=127.0.0.1 [redacted]_agent=\"Test\" status=429 outcome=aborted duration_ms=244",
            $"{now:O} [Warning] DotNetLab.M3UProxyApp.ProxyRequestLogger <-- UPSTREAM GET Xtream get_vod_info source=Transfer client_ip=127.0.0.1 [redacted]_agent=\"Test\" status=429 outcome=completed duration_ms=200",
            $"{now:O} [Error] DotNetLab.M3UProxyApp.ProxyRequestLogger <-- LOCAL GET M3U playlist source=Transfer Extended client_ip=127.0.0.1 [redacted]_agent=\"Test\" status=502 outcome=completed duration_ms=200 error_reason=missing_file",
            $"{now:O} [Warning] DotNetLab.M3UProxyApp.ProxyRequestLogger <-- LOCAL GET XMLTV EPG source=Other source=Transfer client_ip=127.0.0.1 [redacted]_agent=\"Test\" status=451 outcome=completed duration_ms=1",
            $"{now:O} [Error] DotNetLab.M3UProxyApp.Download Download failed job=Transfer M3U exception=IOException: private-error-details"
        ]);
        await File.WriteAllBytesAsync(filePath, new byte[2048]);
        finishFileTransfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
        {
            playlists = new[]
            {
                new { name = "Transfer", serverUrl = baseUrl, username = "user", password = "password", folder = directory, m3u = "file-transfer/m3u", epg = "file-transfer/xmltv" },
                new { name = "Transfer Extended", serverUrl = baseUrl, username = "second", password = "secondary-password", folder = directory, m3u = "file-transfer/m3u", epg = "file-transfer/xmltv" }
            },
            proxy = new { listenUrl = proxyUrl, publicBaseUrl = proxyUrl },
            logging = new { console = new { enabled = false }, file = new { enabled = true, path = logPath } }
        }));
        using var configuration = new ConfigurationManager();
        configuration.AddJsonFile(configPath);
        using var logging = ApplicationLogging.Create(configuration);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var proxyTask = ProxyMode.RunAsync(configuration, cancellation.Token, logging, interactive: false, configurationPath: configPath);

        try
        {
            using var httpClient = new HttpClient();
            var pageUrl = proxyUrl + "/?section=playlists";
            string page;

            while (true)
            {
                try
                {
                    page = await httpClient.GetStringAsync(pageUrl, cancellation.Token);
                    break;
                }
                catch (HttpRequestException) when (proxyTask.IsCompleted is false)
                {
                    await Task.Delay(20, cancellation.Token);
                }
            }

            Assert.That(page, Does.Contain("data-file-size data-size-bytes=\"2048\">2 KB</span>"));
            Assert.That(page, Does.Contain("data-file-size></span>"));
            await using var browser = await Puppeteer.LaunchAsync(new BrowserOptions().CreateLaunchOptions());
            await using var browserPage = await browser.NewPageAsync();
            await browserPage.GoToAsync(pageUrl);
            const string editablePlaylist = "[data-fields] details.playlist:first-child";
            var summarySelector = editablePlaylist + " > summary";
            await using var playlistSummary = await browserPage.WaitForSelectorAsync(summarySelector, new WaitForSelectorOptions { Visible = true, Timeout = 10000 });
            Assert.That(await browserPage.EvaluateExpressionAsync<bool>($"document.querySelector('{editablePlaylist}').open"), Is.False);
            await playlistSummary.ClickAsync();
            await browserPage.ClickAsync("[data-add-playlist]");
            Assert.That(await browserPage.EvaluateExpressionAsync<bool>("document.querySelector('[data-fields] details.playlist:last-child').open"), Is.True);
            await browserPage.ClickAsync("[data-fields] details.playlist:last-child .remove-playlist");
            Assert.That(await browserPage.EvaluateExpressionAsync<bool>($"document.querySelector('{editablePlaylist}').open"), Is.True);
            var buttonSelector = $"[data-fields] [data-update-file='0/update/{kind}']";
            await using var updateButton = await browserPage.WaitForSelectorAsync(buttonSelector, new WaitForSelectorOptions { Visible = true, Timeout = 10000 });
            await updateButton.ClickAsync();
            await using var activeProgress = await browserPage.WaitForFunctionAsync("""
                (selector, total) => {
                    const button = document.querySelector(selector);
                    const row = button.parentElement;
                    const bar = row.querySelector('progress');
                    const amount = row.querySelector('[data-transfer-amount]').textContent;
                    const hasTransferred = amount !== '' && !amount.startsWith('0 B');
                    const correctProgress = total > 0 ? bar.max === total && bar.position > 0 && bar.position < 1 : bar.position === -1;
                    return button.disabled && bar.getClientRects().length > 0 && hasTransferred && correctProgress;
                }
                """, new WaitForFunctionOptions { Timeout = 10000 }, buttonSelector, totalBytes ?? 0);
            await using var dashboard = await browser.NewPageAsync();
            await dashboard.SetViewportAsync(new ViewPortOptions { Width = kind is "m3u" ? 1280 : 375, Height = 800 });
            await dashboard.GoToAsync(proxyUrl);
            Assert.That(await dashboard.EvaluateExpressionAsync<string>("document.querySelector('[data-stream-table] thead th:nth-child(4)').textContent"), Is.EqualTo("Client"));
            var transferTitle = kind is "m3u" ? "M3U playlist" : "EPG guide";
            await using var dashboardProgress = await dashboard.WaitForFunctionAsync("""
                (title, total) => [...document.querySelectorAll('[data-stream-rows] tr')].some(row => {
                    const bar = row.querySelector('progress');
                    const detail = row.querySelector('.stream-transfer');
                    return row.textContent.includes(title) && row.textContent.includes('Upstream') && bar
                        && detail.textContent.includes('KiB')
                        && (total > 0 ? bar.max === total && bar.position > 0 && bar.position < 1 : bar.position === -1);
                })
                """, new WaitForFunctionOptions { Timeout = 10000 }, transferTitle, totalBytes ?? 0);
            Assert.That(new FileInfo(filePath).Length, Is.EqualTo(2048));
            await browserPage.BringToFrontAsync();
            finishFileTransfer.TrySetResult();
            await using var completedUpdate = await browserPage.WaitForFunctionAsync("""
                selector => {
                    const button = document.querySelector(selector);
                    const row = button.parentElement;
                    return !button.disabled && row.querySelector('[role=status]').dataset.state === 'success'
                        && row.querySelector('[data-file-size]').textContent === '128 KB'
                        && row.querySelector('progress').getClientRects().length === 0;
                }
                """, new WaitForFunctionOptions { Timeout = 10000 }, buttonSelector);
            Assert.That(await File.ReadAllBytesAsync(filePath, cancellation.Token), Is.EqualTo(BinaryContent[..FileTransferSize]));

            await using var logsPage = await browser.NewPageAsync();
            var locale = kind is "m3u" ? "sv-SE" : "en-US";
            await logsPage.EvaluateFunctionOnNewDocumentAsync("locale => Object.defineProperty(navigator, 'languages', { get: () => [locale] })", locale);
            await logsPage.GoToAsync(proxyUrl + "/?section=logs");
            await using var generalEntry = await logsPage.WaitForFunctionAsync("""
                () => document.querySelector('[data-log-entries]').textContent.includes('Scheduled download refresh failed')
                """, new WaitForFunctionOptions { Timeout = 10000 });
            var generalText = await logsPage.EvaluateExpressionAsync<string>("document.querySelector('[data-log-entries]').textContent");
            Assert.That(generalText, Does.Not.Contain("job=").And.Not.Contain("Playlist request diagnostic marker").And.Not.Contain("source=Transfer"));
            var newestTime = await logsPage.EvaluateExpressionAsync<string>("document.querySelector('[data-log-entries] time').dateTime");
            Assert.That(DateTimeOffset.Parse(newestTime), Is.EqualTo(newest));
            Assert.That(await logsPage.EvaluateFunctionAsync<bool>("""
                locale => {
                    const time = document.querySelector('[data-log-entries] time');
                    return time.textContent === new Intl.DateTimeFormat(locale, {dateStyle: 'medium', timeStyle: 'medium'}).format(new Date(time.dateTime));
                }
                """, locale), Is.True);
            await logsPage.SelectAsync("[data-log-source]", "1");
            await using var otherLog = await logsPage.WaitForFunctionAsync("""
                () => document.querySelector('[data-log-entries]').textContent.includes('HTTP 418')
                """, new WaitForFunctionOptions { Timeout = 10000 });
            Assert.That(await logsPage.EvaluateExpressionAsync<string>("document.querySelector('[data-log-entries]').textContent"), Does.Not.Contain("HTTP 503"));
            await logsPage.SelectAsync("[data-log-source]", "0");
            await using var logEntry = await logsPage.WaitForFunctionAsync("""
                activity => [...document.querySelectorAll('[data-log-entries] li')].some(row =>
                    row.textContent.includes(activity + ' download') && row.textContent.includes('Completed'))
                """, new WaitForFunctionOptions { Timeout = 10000 }, kind is "m3u" ? "M3U" : "EPG");
            var logText = await logsPage.EvaluateExpressionAsync<string>("document.querySelector('[data-log-entries]').textContent");
            Assert.That(logText, Does.Contain("EPG download · Failed · upstream HTTP 503"));
            Assert.That(logText, Does.Contain("M3U download · Failed · file access error"));
            Assert.That(logText, Does.Not.Contain("HTTP 418").And.Not.Contain("HTTP 451").And.Not.Contain("private-error-details").And.Not.Contain("Scheduled download refresh failed"));
            Assert.That(logText, Does.Contain(locale is "sv-SE" ? "EPG download · Completed · 1,5 KB" : "EPG download · Completed · 1.5 KB"));
            Assert.That(logText, Does.Contain("Xtream get_vod_info · Upstream HTTP 429 · Too Many Requests · 2 occurrences"));
            await logsPage.GoToAsync(proxyUrl + "/?section=logs&errors");
            await using var errorLog = await logsPage.WaitForFunctionAsync("""
                () => document.querySelector('[data-log-entries]').textContent.includes('Transfer Extended · M3U playlist · Proxy HTTP 502 · Local file is missing')
                """, new WaitForFunctionOptions { Timeout = 10000 });
            Assert.That(await logsPage.EvaluateExpressionAsync<string>("document.querySelector('[data-log-entries]').textContent"), Does.Contain("Transfer · Xtream get_vod_info · Upstream HTTP 429 · Too Many Requests · 2 occurrences"));
            await logsPage.SelectAsync("[data-log-source]", "0");
            Assert.That(await httpClient.GetStringAsync(pageUrl, cancellation.Token), Does.Contain("data-file-size data-size-bytes=\"131072\">128 KB</span>"));
            var fileEndpoint = kind is "m3u" ? "get.php" : "xmltv.php";
            var fileUrl = $"{proxyUrl}/{fileEndpoint}?username=user&password=password";
            var upstreamRequests = Volatile.Read(ref fileTransferRequests);
            using var cachedRequest = new HttpRequestMessage(HttpMethod.Get, fileUrl);
            cachedRequest.Headers.UserAgent.ParseAdd("VLC/3.0.21");
            using var cachedResponse = await httpClient.SendAsync(cachedRequest, cancellation.Token);
            Assert.That(cachedResponse.IsSuccessStatusCode, Is.True);
            Assert.That(Volatile.Read(ref fileTransferRequests), Is.EqualTo(upstreamRequests));
            Assert.That(await httpClient.GetStringAsync(proxyUrl + "/_logs?playlist=0", cancellation.Token), Does.Contain("Served from local cache"));
            await dashboard.BringToFrontAsync();
            await using var dashboardCache = await dashboard.WaitForFunctionAsync("""
                title => [...document.querySelectorAll('[data-stream-rows] tr')].some(row => row.textContent.includes(title)
                    && row.textContent.includes('Local cache') && row.textContent.includes('Completed')
                    && row.cells[3].textContent.includes('127.0.0.1') && row.cells[3].querySelector('small')?.textContent === 'VLC/3.0.21'
                    && row.cells[3].offsetWidth > 0 && row.cells[3].getBoundingClientRect().right <= window.innerWidth)
                """, new WaitForFunctionOptions { Timeout = 10000 }, transferTitle);

            await logsPage.BringToFrontAsync();
            await logsPage.ClickAsync("[data-refresh-log]");
            await using var loggedCache = await logsPage.WaitForFunctionAsync("""
                activity => [...document.querySelectorAll('[data-log-entries] li')].some(row =>
                    row.textContent.includes(activity + ' request · Served from local cache'))
                """, new WaitForFunctionOptions { Timeout = 10000 }, kind is "m3u" ? "M3U" : "EPG");

            File.Delete(filePath);
            finishFileTransfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var disconnectedPlayer = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            var firstRequest = httpClient.GetAsync(fileUrl, disconnectedPlayer.Token);

            while (Volatile.Read(ref fileTransferRequests) == upstreamRequests)
            {
                await Task.Delay(20, cancellation.Token);
            }

            await disconnectedPlayer.CancelAsync();
            Assert.That(async () => await firstRequest, Throws.InstanceOf<OperationCanceledException>());

            while (true)
            {
                using var snapshot = JsonDocument.Parse(await httpClient.GetStringAsync(proxyUrl + "/_dashboard/status", cancellation.Token));

                if (snapshot.RootElement.GetProperty("traffic").GetProperty("inFlight").GetInt32() is 0)
                {
                    break;
                }

                await Task.Delay(20, cancellation.Token);
            }

            var retriedRequest = httpClient.GetAsync(fileUrl, cancellation.Token);
            finishFileTransfer.TrySetResult();
            using var retriedResponse = await retriedRequest;
            Assert.That(retriedResponse.IsSuccessStatusCode, Is.True);
            Assert.That(Volatile.Read(ref fileTransferRequests), Is.EqualTo(upstreamRequests + 1));
            Assert.That(await File.ReadAllBytesAsync(filePath, cancellation.Token), Is.EqualTo(BinaryContent[..FileTransferSize]));
        }
        finally
        {
            finishFileTransfer.TrySetResult();
            await cancellation.CancelAsync();

            try
            {
                await proxyTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                logging.Dispose();
                Directory.Delete(directory, true);
            }
        }
    }

    [TestCase(ApplicationMode.Proxy)]
    [TestCase(ApplicationMode.Download)]
    public async Task ServiceMode_RefreshesOnScheduleWithoutInteractiveOutputAndStopsCleanly(ApplicationMode mode)
    {
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();
        var proxyUrl = $"http://127.0.0.1:{port}";
        var directory = Path.Combine(Path.GetTempPath(), $"m3uproxy-service-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var settings = new Dictionary<string, string?>
        {
            ["Browser:Channel"] = "custom",
            ["Browser:ExecutablePath"] = FindChromeExecutablePath(),
            ["Service:RefreshIntervalMinutes"] = "0.004",
            ["Playlists:0:Name"] = "Local provider",
            ["Playlists:0:M3u"] = baseUrl + "/get.php?username=user&password=password",
            ["Playlists:0:Epg"] = baseUrl + "/xmltv.php?username=user&password=password",
            ["Playlists:0:Folder"] = directory,
            ["Proxy:ListenUrl"] = proxyUrl,
            ["Proxy:PublicBaseUrl"] = proxyUrl
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var originalConsole = Spectre.Console.AnsiConsole.Console;
        var originalOutput = Console.Out;
        using var output = new StringWriter();
        Spectre.Console.AnsiConsole.Console = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings { Out = new Spectre.Console.AnsiConsoleOutput(output) });
        Console.SetOut(output);

        try
        {
            var initialRequests = Volatile.Read(ref playlistRequests);
            using var logging = LoggerFactory.Create(builder => builder.ClearProviders());
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var serviceTask = mode is ApplicationMode.Proxy ? ProxyMode.RunAsync(configuration, cancellation.Token, logging, service: true) : DownloadServiceMode.RunAsync(configuration, cancellation.Token, logging);
            HttpResponseMessage? streamResponse = null;

            try
            {
                while (Volatile.Read(ref playlistRequests) < initialRequests + 2)
                {
                    await Task.Delay(20, cancellation.Token);
                }

                if (mode is ApplicationMode.Proxy)
                {
                    using var httpClient = new HttpClient();
                    using var process = Process.GetCurrentProcess();
                    using var serviceResponse = await httpClient.GetAsync(proxyUrl + "/?section=service", cancellation.Token);
                    var servicePage = await serviceResponse.Content.ReadAsStringAsync(cancellation.Token);
                    var version = serviceResponse.Headers.GetValues("X-M3UProxy-Version").Single();
                    var build = Regex.Match(version, @"[+.]build\.(\d+)$");
                    Assert.That(build.Success, Is.True);
                    Assert.That(servicePage, Does.Contain($"Build {build.Groups[1].Value}"));
                    var timestamp = Regex.Match(servicePage, "Service started</strong> <time datetime=\"([^\"]+)\"");
                    Assert.That(timestamp.Success, Is.True);
                    Assert.That(DateTimeOffset.Parse(timestamp.Groups[1].Value), Is.EqualTo(new DateTimeOffset(process.StartTime)).Within(TimeSpan.FromSeconds(2)));
                    using var request = new HttpRequestMessage(HttpMethod.Get, proxyUrl + "/movie/user/password/slow.ts");
                    request.Headers.UserAgent.ParseAdd("VLC/3.0.21 (token=private-value)");
                    request.Headers.Add("X-Forwarded-For", "192.0.2.1");
                    streamResponse = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                    var body = await streamResponse.Content.ReadAsStreamAsync(cancellation.Token);
                    var firstByte = new byte[1];
                    Assert.That(await body.ReadAsync(firstByte, cancellation.Token), Is.EqualTo(1));
                    using var snapshot = JsonDocument.Parse(await httpClient.GetStringAsync(proxyUrl + "/_dashboard/status", cancellation.Token));
                    var streamClient = snapshot.RootElement.GetProperty("activeStreams").EnumerateArray().Single().GetProperty("client");
                    Assert.That(streamClient.GetProperty("ipAddress").GetString(), Is.EqualTo("127.0.0.1"));
                    Assert.That(streamClient.GetProperty("userAgent").GetString(), Does.StartWith("VLC/3.0.21").And.Not.Contain("private-value"));
                    await cancellation.CancelAsync();
                    await serviceTask.WaitAsync(TimeSpan.FromSeconds(10));
                    await streamStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                await cancellation.CancelAsync();

                try
                {
                    await serviceTask.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                }

                streamResponse?.Dispose();
            }

            Assert.That(await File.ReadAllTextAsync(Path.Combine(directory, "Local provider.xmltv")), Is.EqualTo("<tv></tv>"));
            Assert.That(output.ToString(), Is.Empty);
            Assert.That(Directory.GetFiles(directory, "*.download"), Is.Empty);
        }
        finally
        {
            Console.SetOut(originalOutput);
            Spectre.Console.AnsiConsole.Console = originalConsole;
            Directory.Delete(directory, true);
        }
    }

    private static string FindChromeExecutablePath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
            "/usr/bin/google-chrome",
            "/usr/bin/google-chrome-stable"
        };

        return candidates.First(File.Exists);
    }
}
