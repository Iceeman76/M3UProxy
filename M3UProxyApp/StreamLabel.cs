namespace DotNetLab.M3UProxyApp;

internal sealed record StreamLabel(string? Title, string? Detail = null, string? ArtworkUrl = null)
{
    public static string? Readable(string? value)
    {
        var text = value?.Trim();

        return text is { Length: > 0 } && text.Contains("://", StringComparison.Ordinal) is false ? text[..Math.Min(text.Length, 256)] : null;
    }
}
