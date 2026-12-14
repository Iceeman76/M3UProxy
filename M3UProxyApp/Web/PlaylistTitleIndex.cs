using System.Net;
using System.Text.RegularExpressions;

namespace DotNetLab.M3UProxyApp.Web;

internal static class PlaylistTitleIndex
{
    private static readonly Regex epgAttribute = new("""\s+tvg-id\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s,]+))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex nameAttribute = new("""\s+tvg-name\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s,]+))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex logoAttribute = new("""\s+tvg-logo\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s,]+))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static async Task<LocalFileSnapshot<IReadOnlyDictionary<StreamIdentity, PlaylistStream>>> ReadAsync(ProxySource source, string path, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var titles = new Dictionary<StreamIdentity, PlaylistStream>();
        var origins = source.ServerUrls;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        using var reader = new StreamReader(file);
        string? header = null;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            var entry = line.Trim();

            if (entry.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                header = entry;
            }
            else if (entry.Length > 0 && entry[0] is not '#')
            {
                if (header is not null && Uri.TryCreate(source.UpstreamBaseUri, entry, out var uri) && uri.Scheme is "http" or "https" && StreamIdentity.FromPath(uri.AbsolutePath, source) is { } identity)
                {
                    var priority = MatchPriority(uri, source, origins);

                    if (priority >= 0 && (titles.TryGetValue(identity, out var previous) is false || priority > previous.Priority))
                    {
                        var title = ReadTitle(header);
                        var epgId = identity.Kind is "Live" ? ReadAttribute(epgAttribute, header) : null;
                        var logo = identity.Kind is "Live" ? LogoAddress.ReadUrl(WebUtility.HtmlDecode(ReadAttribute(logoAttribute, header, 4096)), source.Username, source.Password) : null;

                        if (title is not null || epgId is not null || logo is not null)
                        {
                            titles[identity] = new PlaylistStream(title, epgId, logo, priority);
                        }
                    }
                }

                header = null;
            }
        }

        return new LocalFileSnapshot<IReadOnlyDictionary<StreamIdentity, PlaylistStream>>(titles, DateTimeOffset.MaxValue);
    }

    private static int MatchPriority(Uri uri, ProxySource source, IReadOnlyList<Uri> origins)
    {
        var sameHost = false;

        foreach (var origin in origins)
        {
            if (origin.IdnHost.Equals(uri.IdnHost, StringComparison.OrdinalIgnoreCase))
            {
                if (origin.Scheme == uri.Scheme && origin.Port == uri.Port)
                {
                    return 2;
                }

                sameHost = true;
            }
        }

        if (sameHost)
        {
            return 1;
        }

        var credentials = ProxySourceResolver.GetPathCredentials(uri.AbsolutePath);

        return credentials == (source.Username, source.Password) ? 0 : -1;
    }

    private static string? ReadTitle(string entry)
    {
        var quote = '\0';

        for (var index = "#EXTINF:".Length; index < entry.Length; index++)
        {
            var character = entry[index];

            if (character == quote)
            {
                quote = '\0';
            }
            else if (quote is '\0')
            {
                if (character is '"' or '\'')
                {
                    quote = character;
                }
                else if (character is ',')
                {
                    return StreamLabel.Readable(entry[(index + 1)..]) ?? StreamLabel.Readable(ReadAttribute(nameAttribute, entry[..index]));
                }
            }
        }

        return StreamLabel.Readable(ReadAttribute(nameAttribute, entry));
    }

    private static string? ReadAttribute(Regex pattern, string entry, int maximumLength = 256)
    {
        var match = pattern.Match(entry);
        var value = match.Groups.Cast<Group>().Skip(1).FirstOrDefault(group => group.Success)?.Value.Trim();

        return value is { Length: > 0 } && value.Length <= maximumLength ? value : null;
    }
}

internal sealed record PlaylistStream(string? Title, string? EpgId, string? LogoUrl, int Priority);
