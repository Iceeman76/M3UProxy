using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp;

internal static class WebInterface
{
    public static void MapEndpoints(WebApplication application, IConfiguration configuration, IReadOnlyList<ProxySource> sources, ChromeContentClient chromeClient, bool service)
    {
        using var templateStream = typeof(WebInterface).Assembly.GetManifestResourceStream("M3UProxy.Web.Index")!;
        using var templateReader = new StreamReader(templateStream);
        var template = templateReader.ReadToEnd();
        var pages = SettingsPage.Create(configuration, sources, service, template);
        application.MapMethods("/", [HttpMethods.Get, HttpMethods.Head], (HttpContext context) =>
        {
            var section = context.Request.Query["section"].ToString();
            var page = pages.GetValueOrDefault(section, pages["proxy"]);
            context.Response.Headers.CacheControl = "no-store";

            return Results.Content(page, "text/html; charset=utf-8");
        });

        var logger = application.Services.GetRequiredService<ILoggerFactory>().CreateLogger<PlaylistConnectionCheck>();
        var connectionCheck = new PlaylistConnectionCheck(chromeClient, logger);
        application.MapPost("/_settings/playlists/{index:int}/check", (int index, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";

            if (context.Request.Headers["X-M3UProxy-Check"].ToString() is not "1")
            {
                return Task.FromResult(Results.StatusCode(StatusCodes.Status403Forbidden));
            }

            return index >= 0 && index < sources.Count ? connectionCheck.RunAsync(sources[index], context.RequestAborted) : Task.FromResult(Results.NotFound());
        });
    }
}
