using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp.LocalVod;
using DotNetLab.M3UProxyApp.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace DotNetLab.M3UProxyApp;

public static class ProxyMode
{
    public static Task<int> RunAsync(IConfiguration configuration, CancellationToken cancellationToken, ILoggerFactory loggerFactory, bool interactive = true, bool service = false, string? configurationPath = null) =>
        RunInstanceAsync(configuration, cancellationToken, loggerFactory, interactive, service, configurationPath, null, null);

    internal static async Task<int> RunInstanceAsync(IConfiguration configuration, CancellationToken cancellationToken, ILoggerFactory loggerFactory, bool interactive, bool service, string? configurationPath, SettingsReloadSignal? reload, Action? started, ProxyTraffic? traffic = null)
    {
        interactive = interactive && service is false;
        traffic ??= new ProxyTraffic();
        var playlists = PlaylistConfiguration.Load(configuration);
        var downloads = PlaylistConfiguration.GetDownloads(playlists);
        var options = configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
        options.MetadataCache.Validate();
        var browserOptions = configuration.GetSection("Browser").Get<BrowserOptions>() ?? new BrowserOptions();
        var sources = ValidatePlaylists(playlists, downloads);
        var logger = loggerFactory.CreateLogger("DotNetLab.M3UProxyApp.Proxy");
        var publicBaseUri = ProxySourceFactory.ValidateBaseUri(options.PublicBaseUrl, "Proxy:PublicBaseUrl");
        var listenUri = ProxySourceFactory.ValidateBaseUri(options.ListenUrl, "Proxy:ListenUrl");
        ProxySourceFactory.ValidateBackupServers(sources, publicBaseUri, listenUri);
        var localPlaylists = PlaylistConfiguration.LoadLocal(configuration);
        PlaylistConfiguration.ValidateSources(sources, localPlaylists);
        var serviceOptions = configuration.GetSection("Service").Get<ServiceOptions>() ?? new ServiceOptions();

        if (service)
        {
            serviceOptions.Validate(ApplicationMode.Proxy);
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddConfiguration(configuration);

        if (service && reload is null)
        {
            ServiceHosting.Configure(builder.Services, loggerFactory);
        }
        else
        {
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(loggerFactory);
        }

        if (reload is not null)
        {
            builder.Services.AddSingleton<IHostLifetime, ProxyInstanceLifetime>();
            builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));
        }

        builder.WebHost.UseUrls(options.ListenUrl);
        using var vodHttp = localPlaylists.Length == 0 ? null : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        var localProviders = new Dictionary<(string?, string?), VodProvider>();
        var configurationDirectory = configurationPath is null ? AppContext.BaseDirectory : Path.GetDirectoryName(Path.GetFullPath(configurationPath, AppContext.BaseDirectory))!;
        var tmdbToken = Environment.GetEnvironmentVariable("M3UPROXY_TMDB_TOKEN");

        foreach (var playlist in localPlaylists)
        {
            var catalogPath = VodLibrary.CatalogPath(configurationDirectory, playlist);
            var metadataClient = new VodMetadataClient(vodHttp!, playlist.UseTmdb ? tmdbToken : null);
            var library = new VodLibrary(playlist, catalogPath, metadataClient, TimeProvider.System, loggerFactory.CreateLogger<VodLibrary>());
            library.Load(Path.Combine(configurationDirectory, "local-vod", "catalog.json"));
            localProviders.Add((playlist.Username, playlist.Password), new VodProvider(library, publicBaseUri, playlist, TimeProvider.System, traffic));
            builder.Services.AddSingleton<IHostedService>(library);
        }

        await using var chromeClient = new ChromeContentClient(browserOptions, loggerFactory.CreateLogger<ChromeContentClient>());
        using var requestRefreshStopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var downloadRefresh = new DownloadRefreshCoordinator(downloads, TimeSpan.FromMinutes(options.DownloadMaxAgeMinutes), loggerFactory, browserOptions, interactive)
        {
            TrackTransfer = TrackTransfer,
            ApplicationStopping = requestRefreshStopping.Token
        };
        var listenerReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        if (service && downloads.Count > 0)
        {
            var schedule = reload is { Outcome: not "initial" } ? serviceOptions with { RefreshOnStartup = false } : serviceOptions;
            builder.Services.AddHostedService(_ => new ScheduledDownloadRefresh(downloadRefresh.UpdateAsync, schedule, loggerFactory.CreateLogger<ScheduledDownloadRefresh>(), listenerReady.Task));
        }

        await using var application = builder.Build();
        using var stopRequestRefreshes = application.Lifetime.ApplicationStopping.Register(requestRefreshStopping.Cancel);
        var metadataFolder = options.MetadataCache.Folder;

        if (configurationPath is not null || string.IsNullOrWhiteSpace(metadataFolder) is false)
        {
            metadataFolder = ApplicationConfiguration.ResolveMetadataCacheFolder(metadataFolder, configurationDirectory);
        }

        using var cache = new MetadataCache(options.MetadataCache, metadataFolder, sources, publicBaseUri, loggerFactory.CreateLogger<MetadataCache>());
        var metadata = sources.ToDictionary(source => source, source => new MetadataRequests(source, chromeClient, publicBaseUri, cache));
        var requestHandler = new ProxyRequestHandler(sources, publicBaseUri, options.ServeDownloadedFiles, chromeClient, downloadRefresh, traffic, metadata, new LogRedactor(configuration), logger);
        var requestLogger = application.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DotNetLab.M3UProxyApp.ProxyRequestLogger");
        application.Use(async (context, next) =>
        {
            using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, application.Lifetime.ApplicationStopping);
            context.RequestAborted = stopping.Token;
            await next(context);
        });
        if (localProviders.Count > 0)
        {
            application.Use((context, next) => localProviders.TryGetValue(VodProvider.Credentials(context.Request), out var provider) ?
                traffic.TrackAsync(context, request => ProxyRequestLogger.LogLocalAsync(request, provider.HandleAsync, provider.Name, requestLogger)) : next(context));
        }

        DashboardPage.MapEndpoints(application, sources, options, downloadRefresh, traffic, cache, metadata.Values.Where(requests => requests.LimitsMovies).ToArray());
        WebInterface.MapEndpoints(application, configuration, sources, chromeClient, downloadRefresh, cache, service, configurationPath, reload, localPlaylists, publicBaseUri);
        RequestDelegate proxyRequest = context => ProxyRequestLogger.LogAsync(context, requestHandler.HandleAsync, sources, options.ServeDownloadedFiles, requestLogger);
        application.MapMethods("/{**path}", [HttpMethods.Get, HttpMethods.Head], context => traffic.TrackAsync(context, proxyRequest));
        logger.LogInformation("Proxy configured listen_url={ListenUrl} public_base_url={PublicBaseUrl}", options.ListenUrl, options.PublicBaseUrl);
        DownloadFileLogger.LogStatus(downloads, logger, DateTime.UtcNow);

        if (interactive)
        {
            WriteStartupInformation(options, sources, publicBaseUri);
        }

        try
        {
            await application.StartAsync(cancellationToken);
        }
        catch
        {
            listenerReady.SetResult(false);
            throw;
        }

        listenerReady.SetResult(true);
        logger.LogInformation("Proxy started with {SourceCount} sources service={Service} version={Version}", sources.Count, service, AppVersion.Full);
        started?.Invoke();

        try
        {
            if (interactive)
            {
                await WaitForExitAsync(application, downloadRefresh, cancellationToken);
            }
            else
            {
                await application.WaitForShutdownAsync(cancellationToken);
            }
        }
        finally
        {
            await requestRefreshStopping.CancelAsync();
            await downloadRefresh.WaitForRequestRefreshesAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        return 0;

        FileTransfer TrackTransfer(DownloadJob job)
        {
            var source = sources.First(source => source.Playlist == job || source.Epg == job);

            return traffic.TrackFile(source.Name, source.Playlist == job ? "M3U" : "EPG", "upstream");
        }
    }

    internal static IReadOnlyList<ProxySource> ValidatePlaylists(IReadOnlyList<Playlist> playlists, IReadOnlyCollection<DownloadJob> downloads)
    {
        if (playlists.Count is 0)
        {
            return [];
        }

        var sources = ProxySourceFactory.Create(playlists);
        DownloadMode.Validate(downloads);

        return sources;
    }

    private sealed class ProxyInstanceLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static async Task WaitForExitAsync(WebApplication application, DownloadRefreshCoordinator downloadRefresh, CancellationToken cancellationToken)
    {
        var shutdownTask = application.WaitForShutdownAsync(cancellationToken);

        while (shutdownTask.IsCompleted is false)
        {
            var commandTask = ProxyKeyMonitor.WaitAsync(cancellationToken);
            var completedTask = await Task.WhenAny(shutdownTask, commandTask);

            if (ReferenceEquals(completedTask, shutdownTask))
            {
                break;
            }

            switch (await commandTask)
            {
                case ProxyCommand.Update:
                    AnsiConsole.MarkupLine("\n[yellow]Updating downloaded files...[/]");
                    await downloadRefresh.UpdateAsync(cancellationToken);
                    AnsiConsole.MarkupLine("\n[green]Proxy is ready.[/] Press [yellow]U[/] to update files. Press [yellow]Q[/] to exit the application.");
                    break;
                case ProxyCommand.Quit:
                    AnsiConsole.MarkupLine("\n[yellow]Stopping proxy...[/]");
                    await application.StopAsync(CancellationToken.None);
                    break;
            }
        }

        await shutdownTask;
    }

    private static void WriteStartupInformation(ProxyOptions options, IEnumerable<ProxySource> sources, Uri publicBaseUri)
    {
        AnsiConsole.MarkupLine($"Proxy listening on [cyan]{Markup.Escape(options.ListenUrl)}[/]. Press [yellow]U[/] to update files. Press [yellow]Q[/] or [grey]Ctrl+C[/] to exit the application.\n");
        AnsiConsole.MarkupLine("Request destinations: LOCAL stays inside the proxy, UPSTREAM contacts the provider. Configure Logging to filter console and file logs.\n");

        if (options.ServeDownloadedFiles)
        {
            AnsiConsole.MarkupLine($"Downloaded files update automatically on M3U and XMLTV requests when they are at least [cyan]{options.DownloadMaxAgeMinutes} minutes[/] old.\n");
            AnsiConsole.MarkupLine("File responses show [cyan]file_source=CACHE[/] or [orange1]file_source=SERVER_REFRESH[/] together with the file age.\n");
        }

        foreach (var source in sources)
        {
            var playlistUrl = new Uri(publicBaseUri, $"get.php?username={Uri.EscapeDataString(source.Username)}&password={Uri.EscapeDataString(source.Password)}&type=m3u_plus&output=ts");
            AnsiConsole.MarkupLine($"[green]{Markup.Escape(source.Name)}[/]");
            AnsiConsole.MarkupLine($"  M3U: {Markup.Escape(PasswordRedactor.Redact(playlistUrl.ToString()))}");
            AnsiConsole.MarkupLine($"  Xtream server: {Markup.Escape(publicBaseUri.GetLeftPart(UriPartial.Authority))}");
            AnsiConsole.MarkupLine($"  Username: {Markup.Escape(source.Username)}");
            AnsiConsole.MarkupLine("  Password: [grey]<same as upstream playlist>[/]\n");
        }
    }
}
