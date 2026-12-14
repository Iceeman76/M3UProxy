using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace DotNetLab.M3UProxyApp;

internal static class LogoAddress
{
    private static readonly Regex validFileName = new(@"\A[a-f0-9]{32}\.(png|jpg|webp)\z", RegexOptions.CultureInvariant);

    public static bool IsValidFileName(string name) => validFileName.IsMatch(name);

    public static string? ReadUrl(string? value, string? username, string? password)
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
            if (Uri.UnescapeDataString(segments[index - 1]) == username && Uri.UnescapeDataString(segments[index]) == password)
            {
                return null;
            }
        }

        return uri.AbsoluteUri;
    }
}
