using System.Diagnostics;
using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp;

internal static class WebInterface
{
    public static void MapEndpoints(WebApplication application, IConfiguration configuration, IReadOnlyList<ProxySource> sources, ChromeContentClient chromeClient, DownloadRefreshCoordinator downloadRefresh, MetadataCache metadataCache, bool service, string? configurationPath, SettingsReloadSignal? reload)
    {
        using var templateStream = typeof(WebInterface).Assembly.GetManifestResourceStream("M3UProxy.Web.Index")!;
        using var templateReader = new StreamReader(templateStream);
        var template = templateReader.ReadToEnd();
        var dashboard = DashboardPage.LoadContent();
        var pages = SettingsPage.Create(configuration, service, template, dashboard, editable: false, reloadable: false);
        var editablePages = configurationPath is null ? pages : SettingsPage.Create(configuration, service, template, dashboard, editable: true, reloadable: reload is not null);
        var serviceStartedAt = service ? ReadServiceStartTime() : (DateTimeOffset?)null;
        var canRestartService = service && configurationPath is not null && OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService();
        var redactor = new LogRedactor(configuration);
        var logReader = new LogReader(configuration.GetSection("Logging:File").Get<FileLogOptions>() ?? new FileLogOptions(), redactor, sources.Any(source => source.Name is "unknown"));
        var logger = application.Services.GetRequiredService<ILoggerFactory>().CreateLogger<PlaylistConnectionCheck>();
        var connectionCheck = new PlaylistConnectionCheck(chromeClient, logger);

        if (OperatingSystem.IsWindows() && canRestartService)
        {
            var serviceRestart = new WindowsServiceRestart(application.Services.GetRequiredService<ILogger<WindowsServiceRestart>>());
            application.MapPost("/_settings/service/restart", serviceRestart.Request);
        }

        application.MapPost("/_settings/proxy/metadata-cache/clear", (HttpContext context) => ClearMetadataCache(context, metadataCache));
        application.MapGet("/_settings/proxy/metadata-cache/status", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            return Results.Json(metadataCache.GetStatus());
        });
        application.MapGet("/_settings/proxy/metadata-cache/entries", (HttpContext context, int? page) =>
        {
            if (SettingsEditor.CheckRequest(context, "proxy") is { } rejection)
            {
                return rejection;
            }

            return Results.Json(metadataCache.GetPage(Math.Max(1, page ?? 1)));
        });

        application.MapMethods("/", [HttpMethods.Get, HttpMethods.Head], (HttpContext context) =>
        {
            var section = context.Request.Query["section"].ToString();
            var editable = configurationPath is not null && SettingsEditor.CanUseEditor(context);
            var availablePages = editable ? editablePages : pages;
            var page = availablePages.GetValueOrDefault(section, availablePages["home"]);
            var showRestart = canRestartService && section.Equals("service", StringComparison.OrdinalIgnoreCase) && SettingsEditor.IsLocalConnection(context);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            context.Response.Headers["X-M3UProxy-Version"] = AppVersion.Full;

            if (section.Equals("proxy", StringComparison.OrdinalIgnoreCase))
            {
                page = page.Replace(SettingsPage.MetadataCachePlaceholder, SettingsEditor.CanUseEditor(context) ? SettingsPage.MetadataCacheControls : "", StringComparison.Ordinal);
            }

            if (section.Equals("playlists", StringComparison.OrdinalIgnoreCase))
            {
                page = page.Replace(SettingsPage.PlaylistsPlaceholder, SettingsPage.RenderPlaylists(sources, editable, connectionCheck), StringComparison.Ordinal);
            }

            if (section.Equals("logs", StringComparison.OrdinalIgnoreCase))
            {
                var logs = SettingsEditor.IsLocalConnection(context) ? SettingsPage.RenderLogs(sources) : "<p class=\"note\">Open Logs on the server itself to read the log.</p>";
                page = page.Replace(SettingsPage.LogsPlaceholder, logs, StringComparison.Ordinal);
            }

            if (reload is not null)
            {
                context.Response.Headers["X-M3UProxy-Instance"] = reload.InstanceId;
                context.Response.Headers["X-M3UProxy-Reload"] = reload.Outcome;
            }

            if (showRestart)
            {
                context.Response.Headers[WindowsServiceRestart.ProcessHeader] = WindowsServiceRestart.ProcessInstance;
            }

            var servicePanel = serviceStartedAt is { } startedAt && section.Equals("service", StringComparison.OrdinalIgnoreCase) ? SettingsPage.RenderServiceControls(startedAt, showRestart) : "";

            return Results.Content(page.Replace("<!--service-controls-->", servicePanel, StringComparison.Ordinal), "text/html; charset=utf-8");
        });

        if (configurationPath is not null)
        {
            SettingsEditor.MapEndpoints(application, configurationPath, sources, downloadRefresh, reload);
        }

        application.MapGet("/_logs", async Task<IResult> (int? playlist, bool? errors, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            if (SettingsEditor.IsLocalConnection(context) is false)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            try
            {
                if (errors is true)
                {
                    return Results.Json(await logReader.ReadErrorsAsync(context.RequestAborted));
                }

                if (playlist is not { } index)
                {
                    return Results.Json(await logReader.ReadGeneralAsync(context.RequestAborted));
                }

                if (index < 0 || index >= sources.Count)
                {
                    return Results.NotFound();
                }

                var source = sources[index];
                var name = redactor.Redact(source.Name);

                if (sources.Count(candidate => redactor.Redact(candidate.Name) == name) > 1)
                {
                    return Results.Json(new LogReadResult([], "The log uses the same name for multiple playlists. Give each playlist a unique name to see its activity here."));
                }

                return Results.Json(await logReader.ReadAsync(source, context.RequestAborted));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        });
        application.MapPost("/_settings/playlists/{index:int}/check", (int index, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            if (context.Request.Headers["X-M3UProxy-Check"].ToString() is not "1")
            {
                return Task.FromResult(Results.StatusCode(StatusCodes.Status403Forbidden));
            }

            return index >= 0 && index < sources.Count ? connectionCheck.RunAsync(sources[index], context.RequestAborted) : Task.FromResult(Results.NotFound());
        });
        application.MapPost("/_settings/playlists/{index:int}/servers/{serverIndex:int}/check", (int index, int serverIndex, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            if (context.Request.Headers["X-M3UProxy-Check"].ToString() is not "1")
            {
                return Task.FromResult(Results.StatusCode(StatusCodes.Status403Forbidden));
            }

            return index >= 0 && index < sources.Count && serverIndex >= 0 && serverIndex < sources[index].ServerUrls.Count
                ? connectionCheck.RunAsync(sources[index], context.RequestAborted, serverIndex)
                : Task.FromResult(Results.NotFound());
        });
    }

    private static DateTimeOffset ReadServiceStartTime()
    {
        using var process = Process.GetCurrentProcess();

        return new DateTimeOffset(process.StartTime);
    }

    private static IResult ClearMetadataCache(HttpContext context, MetadataCache cache)
    {
        if (SettingsEditor.CheckRequest(context, "proxy") is { } rejection)
        {
            return rejection;
        }

        if (context.Request.Headers["X-M3UProxy-Clear-Cache"].ToString() is not "1")
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (cache.Clear() is false)
        {
            return Results.Text("The disk cache could not be fully cleared.", statusCode: StatusCodes.Status500InternalServerError);
        }

        return Results.Text("Metadata cache cleared.");
    }
}
