using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp.LocalVod;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class SettingsEditor(string configurationPath, IReadOnlyList<ProxySource> sources, ILogger<SettingsEditor> logger, LocalMoviePlaylist[]? localPlaylists = null)
{
    private const int MaxReplaceRetries = 4;
    private const string FileUpdateStream = "application/x-ndjson";
    private const string FileUpdateFailure = "The download failed. See the M3U Proxy log for details.";
    private static readonly HashSet<string> Sections = new(StringComparer.OrdinalIgnoreCase) { "proxy", "playlists", "browser", "service", "logging" };
    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonDocumentOptions DocumentOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private readonly string path = Path.GetFullPath(configurationPath, AppContext.BaseDirectory);
    private readonly PlaylistLogoFiles logos = new(configurationPath);
    private readonly SemaphoreSlim saveLock = new(1, 1);
    private int browserTestRunning;

    public static void MapEndpoints(WebApplication application, string configurationPath, IReadOnlyList<ProxySource> sources, DownloadRefreshCoordinator downloadRefresh, SettingsReloadSignal? reload, LocalMoviePlaylist[]? localPlaylists = null)
    {
        var logger = application.Services.GetRequiredService<ILogger<SettingsEditor>>();
        var editor = new SettingsEditor(configurationPath, sources, logger, localPlaylists);
        application.Lifetime.ApplicationStopped.Register(editor.saveLock.Dispose);
        application.MapGet("/_settings/editor.js", () => Results.Stream(typeof(SettingsEditor).Assembly.GetManifestResourceStream("M3UProxy.Web.Editor")!, "text/javascript; charset=utf-8"));
        application.MapGet(PlaylistLogoFiles.Route + "/{name}", (HttpContext context, string name) => editor.logos.ReadAsync(context, name));
        application.MapGet("/_settings/config/{section}", (HttpContext context, string section) => editor.ReadAsync(context, section));
        application.MapPut("/_settings/config/{section}", (HttpContext context, string section) => editor.SaveAsync(context, section));
        application.MapPost("/_settings/browser/test", (Func<HttpContext, Task<IResult>>)editor.TestBrowserAsync);
        application.MapPost("/_settings/playlists/{index:int}/update/{kind}", (HttpContext context, int index, string kind) => editor.UpdateFileAsync(context, index, kind, downloadRefresh));

        if (reload is not null)
        {
            application.MapPost("/_settings/reload", (Func<HttpContext, Task<IResult>>)(context => editor.ReloadAsync(context, reload)));
        }
    }

    private async Task<IResult> TestBrowserAsync(HttpContext context)
    {
        if (CheckRequest(context, "browser") is { } rejection)
        {
            return rejection;
        }

        if (Interlocked.CompareExchange(ref browserTestRunning, 1, 0) is not 0)
        {
            return Results.Text("A browser test is already running.", statusCode: StatusCodes.Status429TooManyRequests);
        }

        try
        {
            var text = await ReadConfigurationAsync(context.RequestAborted);

            if (context.Request.Headers.IfMatch is { Count: > 0 } revision && revision.ToString() != GetRevision(text))
            {
                return StaleConfiguration();
            }

            using var json = new MemoryStream(Encoding.UTF8.GetBytes(text));
            var configuration = ApplicationConfiguration.Load(json, Path.GetDirectoryName(path)!);
            using var loaded = (IDisposable)configuration;
            var browser = configuration.GetSection("Browser").Get<BrowserOptions>() ?? new BrowserOptions();
            ChromeContentClient client;

            try
            {
                client = new ChromeContentClient(browser);
            }
            catch (InvalidOperationException exception)
            {
                logger.LogWarning("Browser test rejected invalid browser settings");

                return Results.Text(exception.Message, statusCode: StatusCodes.Status400BadRequest);
            }

            await using var browserClient = client;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            var version = await browserClient.VerifyAsync(timeout.Token);
            logger.LogInformation("Browser test passed version={Version}", version);

            return Results.Text($"{version} started and loaded the test page.");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested is false)
        {
            logger.LogWarning("Browser test timed out");

            return Results.Text("The browser test timed out.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Browser test failed");

            return Results.Text("The browser test failed. Check the browser settings and the M3U Proxy log.", statusCode: StatusCodes.Status502BadGateway);
        }
        finally
        {
            Volatile.Write(ref browserTestRunning, 0);
        }
    }

    private async Task<IResult> ReloadAsync(HttpContext context, SettingsReloadSignal reload)
    {
        if (CheckRequest(context, "proxy") is { } rejection)
        {
            return rejection;
        }

        try
        {
            var text = await ReadConfigurationAsync(context.RequestAborted);

            if (Validate(text) is { } error)
            {
                return Results.Text(error, statusCode: StatusCodes.Status400BadRequest);
            }

            if (reload.TryRequest(context.Response, text) is false)
            {
                return Results.Text("A configuration reload is already pending.", statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Text("Reload requested. Settings will reconnect when the proxy is ready.", statusCode: StatusCodes.Status202Accepted);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Results.Text("Could not read the selected configuration file.", statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private async Task<IResult> UpdateFileAsync(HttpContext context, int index, string kind, DownloadRefreshCoordinator downloadRefresh)
    {
        if (CheckRequest(context, "playlists") is { } rejection)
        {
            return rejection;
        }

        if (index < 0 || index >= sources.Count)
        {
            return Results.NotFound();
        }

        var source = sources[index];
        var job = kind switch { "m3u" => source.Playlist, "xmltv" => source.Epg, _ => null };

        if (job is null)
        {
            return Results.NotFound();
        }

        if (context.Request.GetTypedHeaders().Accept.Any(media => media.Quality is not 0 && string.Equals(media.MediaType.Value, FileUpdateStream, StringComparison.OrdinalIgnoreCase)))
        {
            await StreamFileUpdateAsync(context, job, downloadRefresh);

            return Results.Empty;
        }

        var result = await downloadRefresh.UpdateFileAsync(job, context.RequestAborted);

        return result is 0
            ? Results.Text($"{Path.GetFileName(job.FilePath)} updated.")
            : Results.Text(FileUpdateFailure, statusCode: StatusCodes.Status502BadGateway);
    }

    private static async Task StreamFileUpdateAsync(HttpContext context, DownloadJob job, DownloadRefreshCoordinator downloadRefresh)
    {
        var response = context.Response;
        response.ContentType = FileUpdateStream;
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var cancellationToken = cancellation.Token;
        await response.StartAsync(cancellationToken);
        var progress = new FileTransferProgress();
        var update = progress.UpdateAsync(job, downloadRefresh, cancellationToken);

        try
        {
            await foreach (var transfer in progress.ReadAsync(cancellationToken))
            {
                var total = transfer.TotalBytes is > 0 ? DownloadMode.FormatBytes(transfer.TotalBytes.Value) : null;
                var amount = DownloadMode.FormatBytes(transfer.BytesReceived);
                await WriteFileUpdateAsync(response, new { transfer.BytesReceived, transfer.TotalBytes, Amount = total is null ? amount : $"{amount} / {total}" }, cancellationToken);
            }

            var result = await update;
            var success = result is 0;
            var message = success ? $"{Path.GetFileName(job.FilePath)} updated." : FileUpdateFailure;
            var sizeBytes = SettingsPage.GetLocalFileSize(job);
            await WriteFileUpdateAsync(response, new { Success = success, Message = message, Size = sizeBytes is { } bytes ? DownloadMode.FormatBytes(bytes) : null, SizeBytes = sizeBytes }, cancellationToken);
        }
        catch
        {
            await cancellation.CancelAsync();
            await ((Task)update).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
    }

    private static async Task WriteFileUpdateAsync<T>(HttpResponse response, T item, CancellationToken cancellationToken)
    {
        await response.WriteAsync(JsonSerializer.Serialize(item, JsonSerializerOptions.Web) + "\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    private sealed class FileTransferProgress : IProgress<DownloadProgress>
    {
        private readonly Channel<DownloadProgress> updates = Channel.CreateBounded<DownloadProgress>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });

        public void Report(DownloadProgress value) => updates.Writer.TryWrite(value);

        public IAsyncEnumerable<DownloadProgress> ReadAsync(CancellationToken cancellationToken) => updates.Reader.ReadAllAsync(cancellationToken);

        public async Task<int> UpdateAsync(DownloadJob job, DownloadRefreshCoordinator downloadRefresh, CancellationToken cancellationToken)
        {
            try
            {
                return await downloadRefresh.UpdateFileAsync(job, cancellationToken, this);
            }
            finally
            {
                updates.Writer.Complete();
            }
        }
    }

    private async Task<IResult> ReadAsync(HttpContext context, string section)
    {
        if (CheckRequest(context, section) is { } rejection)
        {
            return rejection;
        }

        try
        {
            var text = await ReadConfigurationAsync(context.RequestAborted);
            var document = ParseFile(text);
            var value = document[section] ?? (section.Equals("playlists", StringComparison.OrdinalIgnoreCase) ? new JsonArray() : new JsonObject());
            context.Response.Headers.ETag = GetRevision(text);

            if (section.Equals("playlists", StringComparison.OrdinalIgnoreCase) && value is JsonArray rows)
            {
                context.Response.Headers["X-M3UProxy-Running-Playlists"] = GetRunningPlaylistIndices(text, rows);
            }

            return Results.Json(value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Results.Text("Could not read the selected configuration file.", statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private string GetRunningPlaylistIndices(string text, JsonArray rows)
    {
        try
        {
            using var json = new MemoryStream(Encoding.UTF8.GetBytes(text));
            var configuration = ApplicationConfiguration.Load(json, Path.GetDirectoryName(path)!);
            using var loaded = (IDisposable)configuration;
            var indices = sources.Select((source, index) => (source, index)).ToDictionary(entry => DownloadIdentity(entry.source.Playlist, entry.source.Epg), entry => entry.index);
            var configured = new Queue<Playlist>(PlaylistConfiguration.Load(configuration));
            var moviePlaylists = PlaylistConfiguration.LoadLocal(configuration);
            var localIndices = (localPlaylists ?? []).Select((playlist, index) => (playlist, index))
                .ToDictionary(entry => entry.playlist, entry => sources.Count + entry.index);

            if (rows.OfType<JsonObject>().Any(row => string.IsNullOrWhiteSpace(row["MovieFolder"]?.GetValue<string>()) is false) is false)
            {
                foreach (var playlist in moviePlaylists)
                {
                    rows.Add(new JsonObject
                    {
                        ["name"] = playlist.Name, ["movieFolder"] = playlist.MovieFolder, ["username"] = playlist.Username,
                        ["password"] = playlist.Password, ["useTmdb"] = playlist.UseTmdb
                    });
                }
            }

            var configuredLocal = new Queue<LocalMoviePlaylist>(moviePlaylists);

            return string.Join(',', rows.OfType<JsonObject>().Select(row => string.IsNullOrWhiteSpace(row["MovieFolder"]?.GetValue<string>())
                ? IndexOf(configured.Dequeue()) : localIndices.GetValueOrDefault(configuredLocal.Dequeue(), -1)));

            int IndexOf(Playlist playlist) => indices.GetValueOrDefault(DownloadIdentity(playlist.M3u, playlist.Epg), -1);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or FormatException or InvalidOperationException)
        {
            return "";
        }
    }

    private static (string PlaylistPath, string PlaylistUrl, string? EpgPath, string? EpgUrl) DownloadIdentity(DownloadJob m3u, DownloadJob? epg) => (m3u.FilePath, m3u.Url, epg?.FilePath, epg?.Url);

    private async Task<IResult> SaveAsync(HttpContext context, string section)
    {
        if (CheckRequest(context, section) is { } rejection)
        {
            return rejection;
        }

        if (context.Request.HasJsonContentType() is false)
        {
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        var isPlaylists = section.Equals("playlists", StringComparison.OrdinalIgnoreCase);
        context.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = isPlaylists ? PlaylistLogoFiles.MaximumPlaylistSettingsBytes : 1024 * 1024;
        JsonNode? replacement;

        try
        {
            replacement = await JsonNode.ParseAsync(context.Request.Body, NodeOptions, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.Text("The section must be valid JSON.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (isPlaylists ? replacement is not JsonArray : replacement is not JsonObject)
        {
            return Results.Text("The section has an invalid structure.", statusCode: StatusCodes.Status400BadRequest);
        }

        await saveLock.WaitAsync(context.RequestAborted);
        var writtenLogos = new List<string>();
        var committed = false;

        try
        {
            var current = await ReadConfigurationAsync(context.RequestAborted);

            if (context.Request.Headers.IfMatch.ToString() != GetRevision(current))
            {
                return StaleConfiguration();
            }

            var uploads = replacement is JsonArray playlists ? PlaylistLogoFiles.ReadUploads(playlists) : [];
            var document = ParseFile(current);
            var key = document.Select(property => property.Key).FirstOrDefault(name => name.Equals(section, StringComparison.OrdinalIgnoreCase)) ?? section;
            document[key] = replacement;

            if (isPlaylists && document.Select(property => property.Key).FirstOrDefault(name => name.Equals("LocalVod", StringComparison.OrdinalIgnoreCase)) is { } legacyKey)
            {
                document.Remove(legacyKey);
            }

            var updated = document.ToJsonString(WriteOptions) + Environment.NewLine;

            if (Validate(updated) is { } error)
            {
                return Results.Text(error, statusCode: StatusCodes.Status400BadRequest);
            }

            foreach (var upload in uploads)
            {
                await logos.StoreAsync(upload, context.RequestAborted);
                writtenLogos.Add(upload.Name);
            }

            if (await ReplaceFileAsync(updated, current, context.RequestAborted) is false)
            {
                return StaleConfiguration();
            }

            committed = true;
            context.Response.Headers.ETag = GetRevision(updated);

            return Results.Text("Saved to appsettings. Reload settings to apply the changes.");
        }
        catch (FormatException)
        {
            return Results.Text("Choose a PNG, JPEG or WebP logo up to 1 MiB with a matching file extension.", statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            logger.LogWarning(exception, "Could not save configuration section={Section} error_code={ErrorCode}", ProxyRequestLogger.SingleLine(section), exception.HResult);

            return exception switch
            {
                IOException io when IsReplaceRemovalFailure(io) => Results.Text("Windows could not replace appsettings.json. Your changes were not saved. Close any program using the file and try again.", statusCode: StatusCodes.Status423Locked),
                IOException io when IsSharingViolation(io) => Results.Text("The configuration file is locked by another process. Close the other program and try again.", statusCode: StatusCodes.Status423Locked),
                UnauthorizedAccessException => Results.Text("The app account needs permission to replace the configuration file in its directory.", statusCode: StatusCodes.Status500InternalServerError),
                JsonException or ArgumentException => Results.Text("Could not save the settings because the configuration could not be edited as JSON.", statusCode: StatusCodes.Status400BadRequest),
                _ => Results.Text("Could not write the configuration file. See the M3U Proxy log for details.", statusCode: StatusCodes.Status500InternalServerError)
            };
        }
        finally
        {
            if (committed is false)
            {
                foreach (var name in writtenLogos)
                {
                    try
                    {
                        logos.Delete(name);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(exception, "Could not remove an unused playlist logo");
                    }
                }
            }

            saveLock.Release();
        }
    }

    internal static IResult? CheckRequest(HttpContext context, string section)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

        var origin = context.Request.Headers.Origin.ToString();
        var requestOrigin = $"{context.Request.Scheme}://{context.Request.Host}";

        if (origin.Length > 0 && origin.Equals(requestOrigin, StringComparison.OrdinalIgnoreCase) is false)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Sections.Contains(section) ? null : Results.NotFound();
    }

    private string? Validate(string json)
    {
        using var buffer = new MemoryStream(Encoding.UTF8.GetBytes(json));
        IConfigurationRoot configuration;

        try
        {
            configuration = ApplicationConfiguration.Load(buffer, Path.GetDirectoryName(path)!);
        }
        catch (Exception exception) when (exception is IOException or FormatException or ArgumentException or InvalidOperationException)
        {
            return "The settings contain an invalid value or path.";
        }

        using var loadedConfiguration = (IDisposable)configuration;

        try
        {
            var proxy = configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
            var listenUri = ProxySourceFactory.ValidateBaseUri(proxy.ListenUrl, "Proxy:ListenUrl");
            var publicBaseUri = ProxySourceFactory.ValidateBaseUri(proxy.PublicBaseUrl, "Proxy:PublicBaseUrl");
            proxy.MetadataCache.Validate();
            var playlists = PlaylistConfiguration.Load(configuration);
            var configuredSources = ProxyMode.ValidatePlaylists(playlists, PlaylistConfiguration.GetDownloads(playlists));
            PlaylistConfiguration.ValidateSources(configuredSources, PlaylistConfiguration.LoadLocal(configuration));
            ProxySourceFactory.ValidateBackupServers(configuredSources, publicBaseUri, listenUri);
            var service = configuration.GetSection("Service").Get<ServiceOptions>() ?? new ServiceOptions();
            service.Validate(ApplicationMode.Proxy);
            var browser = configuration.GetSection("Browser").Get<BrowserOptions>() ?? new BrowserOptions();
            browser.CreateLaunchOptions();
            ValidateLogging(configuration.GetSection("Logging"));

            return null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or FormatException)
        {
            return new LogRedactor(configuration).Redact(exception.Message);
        }
    }

    private static void ValidateLogging(IConfigurationSection logging)
    {
        logging.GetValue("Console:Enabled", true);
        var file = logging.GetSection("File").Get<FileLogOptions>() ?? new FileLogOptions();

        if (file.MaxFileSizeBytes < 256 || file.RetainedFileCount < 1)
        {
            throw new InvalidOperationException("File logging requires a size of at least 256 bytes and at least one retained file.");
        }

        foreach (var section in new[] { "LogLevel", "Console:LogLevel", "File:LogLevel" })
        {
            foreach (var level in logging.GetSection(section).GetChildren())
            {
                if (Enum.TryParse<LogLevel>(level.Value, true, out var value) is false || Enum.IsDefined(value) is false)
                {
                    throw new InvalidOperationException("Select a valid level for every logging category.");
                }
            }
        }
    }

    private async Task<string> ReadConfigurationAsync(CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
        using var reader = new StreamReader(stream);

        return await reader.ReadToEndAsync(cancellationToken);
    }

    private async Task<bool> ReplaceFileAsync(string data, string expected, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".m3uproxy-{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = OpenStagingFile(temporary))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(data), cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var latest = await ReadConfigurationAsync(cancellationToken);

                    if (string.Equals(latest, expected, StringComparison.Ordinal) is false)
                    {
                        return false;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    File.Replace(temporary, path, destinationBackupFileName: null);

                    return true;
                }
                catch (IOException exception) when (attempt < MaxReplaceRetries && (IsSharingViolation(exception) || IsReplaceRemovalFailure(exception)))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * (attempt + 1)), cancellationToken);
                }
            }
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not remove temporary configuration file");
            }
        }
    }

    private static bool IsSharingViolation(IOException exception) => OperatingSystem.IsWindows() && exception.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021);

    private static bool IsReplaceRemovalFailure(IOException exception) => OperatingSystem.IsWindows() && exception.HResult is unchecked((int)0x80070497);

    private FileStream OpenStagingFile(string temporary)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);

            return new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.Asynchronous, security);
        }

        return new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous, UnixCreateMode = File.GetUnixFileMode(path) });
    }

    private static JsonObject ParseFile(string text) => JsonNode.Parse(text, NodeOptions, DocumentOptions) as JsonObject ?? throw new JsonException("Expected a JSON object.");

    private static string GetRevision(string text) => $"\"{Convert.ToHexString(Hash(text))}\"";

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static IResult StaleConfiguration() => Results.Text("The file changed after you opened the editor. Close and reopen it to load the latest settings.", statusCode: StatusCodes.Status409Conflict);
}
