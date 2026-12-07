using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetLab.M3UProxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class SettingsEditor(string configurationPath, IReadOnlyList<ProxySource> sources, ILogger<SettingsEditor> logger)
{
    private static readonly HashSet<string> Sections = new(StringComparer.OrdinalIgnoreCase) { "proxy", "playlists", "browser", "service", "logging" };
    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonDocumentOptions DocumentOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private readonly string path = Path.GetFullPath(configurationPath, AppContext.BaseDirectory);
    private readonly SemaphoreSlim saveLock = new(1, 1);
    private int browserTestRunning;

    public static void MapEndpoints(WebApplication application, string configurationPath, IReadOnlyList<ProxySource> sources, DownloadRefreshCoordinator downloadRefresh, SettingsReloadSignal? reload)
    {
        var logger = application.Services.GetRequiredService<ILogger<SettingsEditor>>();
        var editor = new SettingsEditor(configurationPath, sources, logger);
        application.Lifetime.ApplicationStopped.Register(editor.saveLock.Dispose);
        application.MapGet("/_settings/editor.js", () => Results.Stream(typeof(SettingsEditor).Assembly.GetManifestResourceStream("M3UProxy.Web.Editor")!, "text/javascript; charset=utf-8"));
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
            var text = await File.ReadAllTextAsync(path, context.RequestAborted);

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
            var text = await File.ReadAllTextAsync(path, context.RequestAborted);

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

        var result = await downloadRefresh.UpdateFileAsync(job, context.RequestAborted);

        return result is 0
            ? Results.Text($"{Path.GetFileName(job.FilePath)} updated.")
            : Results.Text("The download failed. See the M3U Proxy log for details.", statusCode: StatusCodes.Status502BadGateway);
    }

    private async Task<IResult> ReadAsync(HttpContext context, string section)
    {
        if (CheckRequest(context, section) is { } rejection)
        {
            return rejection;
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, context.RequestAborted);
            var document = ParseFile(text);
            var value = document[section] ?? (section.Equals("playlists", StringComparison.OrdinalIgnoreCase) ? new JsonArray() : new JsonObject());
            context.Response.Headers.ETag = GetRevision(text);

            if (section.Equals("playlists", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers["X-M3UProxy-Running-Playlists"] = GetRunningPlaylistIndices(text);
            }

            return Results.Json(value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Results.Text("Could not read the selected configuration file.", statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private string GetRunningPlaylistIndices(string text)
    {
        try
        {
            using var json = new MemoryStream(Encoding.UTF8.GetBytes(text));
            var configuration = ApplicationConfiguration.Load(json, Path.GetDirectoryName(path)!);
            using var loaded = (IDisposable)configuration;
            var indices = sources.Select((source, index) => (source, index)).ToDictionary(entry => (entry.source.Playlist, entry.source.Epg), entry => entry.index);
            var configured = PlaylistConfiguration.Load(configuration);

            return string.Join(',', configured.Select(playlist => indices.GetValueOrDefault((playlist.M3u, playlist.Epg), -1)));
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or FormatException or InvalidOperationException)
        {
            return "";
        }
    }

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

        context.Features.GetRequiredFeature<IHttpMaxRequestBodySizeFeature>().MaxRequestBodySize = 1024 * 1024;
        JsonNode? replacement;

        try
        {
            replacement = await JsonNode.ParseAsync(context.Request.Body, NodeOptions, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.Text("The section must be valid JSON.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (section.Equals("playlists", StringComparison.OrdinalIgnoreCase) ? replacement is not JsonArray : replacement is not JsonObject)
        {
            return Results.Text("The section has an invalid structure.", statusCode: StatusCodes.Status400BadRequest);
        }

        await saveLock.WaitAsync(context.RequestAborted);

        try
        {
            var current = await File.ReadAllTextAsync(path, context.RequestAborted);

            if (context.Request.Headers.IfMatch.ToString() != GetRevision(current))
            {
                return StaleConfiguration();
            }

            var document = ParseFile(current);
            var key = document.Select(property => property.Key).FirstOrDefault(name => name.Equals(section, StringComparison.OrdinalIgnoreCase)) ?? section;
            document[key] = replacement;
            var updated = document.ToJsonString(WriteOptions) + Environment.NewLine;

            if (Validate(updated) is { } error)
            {
                return Results.Text(error, statusCode: StatusCodes.Status400BadRequest);
            }

            var latest = await File.ReadAllTextAsync(path, context.RequestAborted);

            if (string.Equals(latest, current, StringComparison.Ordinal) is false)
            {
                return StaleConfiguration();
            }

            await ReplaceFileAsync(updated, context.RequestAborted);
            context.Response.Headers.ETag = GetRevision(updated);

            return Results.Text("Saved to appsettings. Reload settings to apply the changes.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Results.Text("Could not save the selected configuration file. Check its permissions and contents.", statusCode: StatusCodes.Status500InternalServerError);
        }
        finally
        {
            saveLock.Release();
        }
    }

    private static IResult? CheckRequest(HttpContext context, string section)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

        if (CanUseEditor(context) is false)
        {
            return Results.Text("Open Settings on the server itself or through HTTPS to edit the file.", statusCode: StatusCodes.Status403Forbidden);
        }

        var origin = context.Request.Headers.Origin.ToString();
        var requestOrigin = $"{context.Request.Scheme}://{context.Request.Host}";

        if (origin.Length > 0 && origin.Equals(requestOrigin, StringComparison.OrdinalIgnoreCase) is false)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Sections.Contains(section) ? null : Results.NotFound();
    }

    public static bool CanUseEditor(HttpContext context) => context.Request.IsHttps || IsLocalConnection(context);

    private static bool IsLocalConnection(HttpContext context)
    {
        var remote = NormalizeAddress(context.Connection.RemoteIpAddress);
        var local = NormalizeAddress(context.Connection.LocalIpAddress);

        if (remote is null || local is null || (IPAddress.IsLoopback(remote) is false && remote.Equals(local) is false))
        {
            return false;
        }

        var host = context.Request.Host.Host.Trim('[', ']');

        return IPAddress.TryParse(host, out var address)
            ? local.Equals(NormalizeAddress(address))
            : IPAddress.IsLoopback(local) && host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static IPAddress? NormalizeAddress(IPAddress? address) => address?.IsIPv4MappedToIPv6 is true ? address.MapToIPv4() : address;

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
            ProxySourceFactory.ValidateBaseUri(proxy.ListenUrl, "Proxy:ListenUrl");
            ProxySourceFactory.ValidateBaseUri(proxy.PublicBaseUrl, "Proxy:PublicBaseUrl");
            var playlists = PlaylistConfiguration.Load(configuration);
            ProxyMode.ValidatePlaylists(playlists, PlaylistConfiguration.GetDownloads(playlists));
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

    private async Task ReplaceFileAsync(string data, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".m3uproxy-{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = OpenStagingFile(temporary))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(data), cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Replace(temporary, path, destinationBackupFileName: null);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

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
