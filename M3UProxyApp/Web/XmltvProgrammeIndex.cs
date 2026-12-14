using System.Globalization;
using System.Xml;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class XmltvProgrammeIndex(Dictionary<string, List<GuideProgramme>> channels, Dictionary<string, string> logos)
{
    private static readonly TimeSpan Horizon = TimeSpan.FromHours(6);
    private static readonly string[] timeFormats = ["yyyyMMddHHmmss zzz", "yyyyMMddHHmmsszzz", "yyyyMMddHHmmss"];

    public static async Task<LocalFileSnapshot<XmltvProgrammeIndex>> ReadAsync(ProxySource source, string path, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var horizon = now + Horizon;
        var channels = new Dictionary<string, List<GuideProgramme>>(StringComparer.Ordinal);
        var logos = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        using var guide = XmlReader.Create(file, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true });

        while (await guide.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (guide.NodeType is not XmlNodeType.Element)
            {
                continue;
            }

            if (guide.LocalName is "channel" && guide.GetAttribute("id") is { Length: > 0 } id)
            {
                if (await ReadLogoAsync(guide, source, cancellationToken) is { } logo)
                {
                    logos.TryAdd(id, logo);
                }

                continue;
            }

            if (guide.LocalName is not "programme" || guide.GetAttribute("channel") is not { Length: > 0 } channel ||
                TryReadTime(guide.GetAttribute("start"), out var start) is false || start >= horizon ||
                TryReadTime(guide.GetAttribute("stop"), out var stop) is false || stop <= now || stop <= start)
            {
                continue;
            }

            if (await ReadTitleAsync(guide, cancellationToken) is not { } title)
            {
                continue;
            }

            if (channels.TryGetValue(channel, out var programmes) is false)
            {
                programmes = [];
                channels.Add(channel, programmes);
            }

            programmes.Add(new GuideProgramme(title, start, stop));
        }

        foreach (var programmes in channels.Values)
        {
            programmes.Sort((left, right) => right.StartsAt.CompareTo(left.StartsAt));
        }

        return new LocalFileSnapshot<XmltvProgrammeIndex>(new XmltvProgrammeIndex(channels, logos), horizon);
    }

    public GuideProgramme? GetCurrent(string channel, DateTimeOffset now) =>
        channels.TryGetValue(channel, out var programmes) ? programmes.Find(item => item.StartsAt <= now && now < item.EndsAt) : null;

    public string? GetLogo(string channel) => logos.GetValueOrDefault(channel);

    private static async Task<string?> ReadLogoAsync(XmlReader guide, ProxySource source, CancellationToken cancellationToken)
    {
        using var channel = guide.ReadSubtree();

        while (await channel.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (channel.Depth is 1 && channel.NodeType is XmlNodeType.Element && channel.LocalName is "icon" && LogoAddress.ReadUrl(channel.GetAttribute("src"), source.Username, source.Password) is { } logo)
            {
                return logo;
            }
        }

        return null;
    }
    private static bool TryReadTime(string? value, out DateTimeOffset result) =>
        DateTimeOffset.TryParseExact(value, timeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out result);

    private static async Task<string?> ReadTitleAsync(XmlReader guide, CancellationToken cancellationToken)
    {
        using var programme = guide.ReadSubtree();

        while (await programme.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (programme.Depth is 1 && programme.NodeType is XmlNodeType.Element && programme.LocalName is "title" && StreamLabel.Readable(await programme.ReadElementContentAsStringAsync()) is { } title)
            {
                return title;
            }
        }

        return null;
    }
}

internal sealed record GuideProgramme(string Title, DateTimeOffset StartsAt, DateTimeOffset EndsAt);
