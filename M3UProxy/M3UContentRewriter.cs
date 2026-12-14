using System.Text.RegularExpressions;

namespace DotNetLab.M3UProxy;

public static class M3UContentRewriter
{
    public static string Rewrite(string content, Uri upstreamBaseUri, Uri proxyBaseUri)
    {
        var upstreamOrigin = upstreamBaseUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        var proxyOrigin = proxyBaseUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');

        const string boundary = """(?=$|[\s/'"?#<>\\])""";
        const string skipArtwork = """(?!(?:\\?/)(?:images|artwork|logos|posters)(?=$|[\s/'"?#<>\\])|(?:\\?/)[^\s'"?#<>]*\.(?:avif|bmp|gif|ico|jpe?g|png|svg|webp)(?=$|[\s'"?#<>]))""";
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        var plain = content.Contains(upstreamOrigin, StringComparison.OrdinalIgnoreCase) ? Regex.Replace(content, Regex.Escape(upstreamOrigin) + boundary + skipArtwork, _ => proxyOrigin, options) : content;

        if (plain.Contains(@"\/", StringComparison.Ordinal) is false)
        {
            return plain;
        }

        var escapedUpstream = upstreamOrigin.Replace("/", @"\/", StringComparison.Ordinal);
        var escapedProxy = proxyOrigin.Replace("/", @"\/", StringComparison.Ordinal);

        return Regex.Replace(plain, Regex.Escape(escapedUpstream) + boundary + skipArtwork, _ => escapedProxy, options);
    }

    public static string Rewrite(string content, IReadOnlyList<Uri> upstreamOrigins, Uri proxyBaseUri)
    {
        foreach (var origin in upstreamOrigins)
        {
            content = Rewrite(content, origin, proxyBaseUri);
        }

        return content;
    }
}
