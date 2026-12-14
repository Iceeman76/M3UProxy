using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DotNetLab.M3UProxyApp;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace DotNetLab.M3UProxy.Tests;

public sealed class MetadataCacheTests
{
    private static readonly ProxySource source = ProxyTestFactory.CreateSource();
    private static readonly Uri publicBaseUri = new("http://127.0.0.1:5050");
    private static readonly MetadataKey movie = new(source, "get_vod_info", "1");
    private static readonly MetadataReply reply = new(200, "application/json", """{"info":{"name":"Example movie"}}""", null);
    private DirectoryInfo directory = null!;

    [SetUp]
    public void SetUp() => directory = Directory.CreateTempSubdirectory("m3uproxy-metadata-");

    [TearDown]
    public void TearDown() => directory.Delete(recursive: true);

    [Test]
    public void Restore_PreservesAgeAndExpiresAtUpstreamLimit()
    {
        var clock = new CacheClock();
        var limitedReply = reply with { MaxAge = TimeSpan.FromMinutes(2) };

        using (var cache = Open(clock: clock))
        {
            Store(cache, movie, limitedReply);
        }

        clock.Advance(TimeSpan.FromMinutes(1));

        using (var cache = Open(clock: clock))
        {
            Assert.That(cache.Get(movie), Is.EqualTo(limitedReply));
            Assert.That(cache.GetPage(1).Items.Single().AgeSeconds, Is.EqualTo(60));
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        using var expired = Open(clock: clock);
        Assert.That(expired.Get(movie), Is.Null);
        Assert.That(DiskEntries(), Is.Empty);
    }

    [Test]
    public void Clear_RemovesPersistedEntriesAndRejectsEarlierRequests()
    {
        using (var cache = Open())
        {
            var generation = cache.Generation;
            Store(cache, movie, reply);
            Assert.That(cache.Clear(), Is.True);
            cache.Store(movie, reply, 15, generation, new CachedMetadataDescription("Example movie", null));
        }

        using var restarted = Open();
        Assert.That(restarted.Get(movie), Is.Null);
        Assert.That(DiskEntries(), Is.Empty);
    }

    [Test]
    public void Restore_ReadsMovieAndEpisodeArtworkWithSeriesFallback()
    {
        var movieReply = reply with { Content = """{"info":{"name":"Example movie","movie_image":"https://images.example/movie.jpg"}}""" };
        var seriesReply = reply with
        {
            Content = """
                {
                  "info": {"name":"Example series","cover":"https://images.example/series.jpg"},
                  "episodes": {"1":[
                    {"id":"10","info":{"movie_image":"https://images.example/episode.jpg"}},
                    {"id":"11","info":{"movie_image":"https://provider.example/user/password/private.jpg"}}
                  ]}
                }
                """
        };

        using (var cache = Open())
        {
            Store(cache, movie, movieReply);
            Store(cache, new MetadataKey(source, "get_series_info", "2"), seriesReply);
        }

        using var restarted = Open();
        Assert.That(restarted.GetStreamLabel(source, new StreamIdentity("Movie", "1"))?.ArtworkUrl, Is.EqualTo("https://images.example/movie.jpg"));
        Assert.That(restarted.GetStreamLabel(source, new StreamIdentity("Series", "10"))?.ArtworkUrl, Is.EqualTo("https://images.example/episode.jpg"));
        Assert.That(restarted.GetStreamLabel(source, new StreamIdentity("Series", "11"))?.ArtworkUrl, Is.EqualTo("https://images.example/series.jpg"));
    }

    [Test]
    public void Restore_SkipsCorruptEntriesAndChangedCredentials()
    {
        using (var cache = Open())
        {
            Store(cache, movie, reply);
            Store(cache, movie with { Id = "2" }, reply);
        }

        File.WriteAllText(DiskEntries().First(), "{broken");

        using (var repaired = Open())
        {
            Assert.That(repaired.GetStatus().MovieEntries, Is.EqualTo(1));
        }

        var changed = source with { Password = "changed" };
        using var restarted = Open(sourceOverride: changed);
        Assert.That(restarted.Get(movie with { Source = changed }), Is.Null);
        Assert.That(DiskEntries(), Is.Empty);
    }

    [Test]
    public void Restore_DoesNotReloadEvictedEntries()
    {
        var options = new MetadataCacheOptions { MaxSizeMiB = 1 };
        var newest = movie with { Id = "2" };
        var largeReply = reply with { Content = reply.Content + new string(' ', 300_000) };

        using (var cache = Open(options))
        {
            Store(cache, movie, largeReply);
            Store(cache, newest, largeReply);
            Assert.That(cache.Get(movie), Is.Null);
        }

        using var restarted = Open(options);
        Assert.That(restarted.Get(movie), Is.Null);
        Assert.That(restarted.Get(newest), Is.EqualTo(largeReply));
        Assert.That(DiskEntries(), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Proxy_ServesRestoredMetadataAndCountsTheCacheHit()
    {
        const int weekInMinutes = 10_080;
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var address = new Uri($"http://127.0.0.1:{((IPEndPoint)reservation.LocalEndpoint).Port}");
        reservation.Stop();
        var configurationPath = Path.Combine(directory.FullName, "appsettings.json");
        await File.WriteAllTextAsync(configurationPath, JsonSerializer.Serialize(new
        {
            Proxy = new { ListenUrl = address.AbsoluteUri, PublicBaseUrl = address.AbsoluteUri, MetadataCache = new { Folder = "custom-cache", MaxAgeMinutes = weekInMinutes } },
            Playlists = new[] { new { source.Name, ServerUrl = source.UpstreamBaseUri.AbsoluteUri, source.Username, source.Password, VodInfoCacheMinutes = weekInMinutes } }
        }));
        var configuration = ApplicationConfiguration.Load(configurationPath);
        using var loaded = (IDisposable)configuration;

        var clock = new CacheClock();
        clock.Advance(TimeSpan.FromDays(-2));

        using (var cache = new MetadataCache(new MetadataCacheOptions { MaxAgeMinutes = weekInMinutes }, Path.Combine(directory.FullName, "custom-cache"), [source], address, NullLogger.Instance, clock))
        {
            cache.Store(movie, reply, weekInMinutes, cache.Generation, new CachedMetadataDescription("Example movie", null));
        }

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var http = new HttpClient { BaseAddress = address };
        var proxy = ProxyMode.RunAsync(configuration, cancellation.Token, NullLoggerFactory.Instance, interactive: false, configurationPath: configurationPath);

        try
        {
            const string dashboard = "/_dashboard/status";

            while (true)
            {
                try
                {
                    using var response = await http.GetAsync(dashboard, cancellation.Token);
                    response.EnsureSuccessStatusCode();
                    break;
                }
                catch (HttpRequestException) when (proxy.IsCompleted is false)
                {
                    await Task.Delay(20, cancellation.Token);
                }
            }

            var content = await http.GetStringAsync("/player_api.php?username=user&password=password&action=get_vod_info&vod_id=1", cancellation.Token);
            using var snapshot = JsonDocument.Parse(await http.GetStringAsync(dashboard, cancellation.Token));
            var history = snapshot.RootElement.GetProperty("traffic").GetProperty("history").EnumerateArray();
            Assert.That(content, Is.EqualTo(reply.Content));
            Assert.That(history.Sum(bucket => bucket.GetProperty("cacheHits").GetInt64()), Is.EqualTo(1));

            using var clear = new HttpRequestMessage(HttpMethod.Post, "/_settings/proxy/metadata-cache/clear");
            clear.Headers.Add("X-M3UProxy-Clear-Cache", "1");
            using var cleared = await http.SendAsync(clear, cancellation.Token);
            cleared.EnsureSuccessStatusCode();
            Assert.That(DiskEntries(), Is.Empty);
        }
        finally
        {
            await cancellation.CancelAsync();
            await proxy.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private MetadataCache Open(MetadataCacheOptions? options = null, ProxySource? sourceOverride = null, TimeProvider? clock = null) =>
        new(options ?? new MetadataCacheOptions(), directory.FullName, [sourceOverride ?? source], publicBaseUri, NullLogger.Instance, clock);

    private string[] DiskEntries() => Directory.GetFiles(directory.FullName, "*.entry", SearchOption.AllDirectories);

    private static void Store(MetadataCache cache, MetadataKey key, MetadataReply metadata) =>
        cache.Store(key, metadata, 15, cache.Generation, new CachedMetadataDescription("Example movie", null));

    private sealed class CacheClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => now;

        public override long GetTimestamp() => 0;

        public void Advance(TimeSpan amount) => now += amount;
    }
}
