using Microsoft.AspNetCore.WebUtilities;

namespace DotNetLab.M3UProxyApp.Web;

internal static class ChannelLogo
{
    public static string? ReadUrl(string? value, ProxySource source)
    {
        if (value is not { Length: > 0 and <= 4096 } || Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) is false || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
        {
            return null;
        }

        var query = QueryHelpers.ParseQuery(uri.Query);

        if (query.ContainsKey("username") || query.ContainsKey("password"))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        for (var index = 1; index < segments.Length; index++)
        {
            if (Uri.UnescapeDataString(segments[index - 1]) == source.Username && Uri.UnescapeDataString(segments[index]) == source.Password)
            {
                return null;
            }
        }

        return uri.AbsoluteUri;
    }
}
