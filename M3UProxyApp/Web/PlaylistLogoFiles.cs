using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class PlaylistLogoFiles(string configurationPath)
{
    public const int MaximumImageBytes = 1024 * 1024;
    public const int MaximumPlaylistSettingsBytes = 8 * 1024 * 1024;
    public const string UploadProperty = "$logoUpload";
    public const string Route = "/_playlist-logos";
    private readonly string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configurationPath, AppContext.BaseDirectory))!, "logos");

    public static string Address(string name) => $"{Route}/{name}";

    public static IReadOnlyList<PlaylistLogoUpload> ReadUploads(JsonArray playlists)
    {
        var uploads = new List<PlaylistLogoUpload>();
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in playlists)
        {
            if (node is not JsonObject playlist || playlist.TryGetPropertyValue(UploadProperty, out var value) is false)
            {
                continue;
            }

            var name = ReadString(playlist["logoFile"]);
            var base64 = ReadString(value);

            if (name is null || LogoAddress.IsValidFileName(name) is false || names.Add(name) is false || base64 is null || base64.Length > (MaximumImageBytes + 2) / 3 * 4)
            {
                throw new FormatException("Choose a PNG, JPEG or WebP logo up to 1 MiB.");
            }

            var bytes = Convert.FromBase64String(base64);

            if (bytes.Length > MaximumImageBytes || ContentType(name, bytes) is null)
            {
                throw new FormatException("Choose a PNG, JPEG or WebP logo up to 1 MiB with a matching file extension.");
            }

            uploads.Add(new PlaylistLogoUpload(name, bytes));
            playlist.Remove(UploadProperty);
        }

        return uploads;
    }

    public async Task StoreAsync(PlaylistLogoUpload upload, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var staged = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");

        try
        {
            await File.WriteAllBytesAsync(staged, upload.Bytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staged, FilePath(upload.Name));
        }
        finally
        {
            File.Delete(staged);
        }
    }

    public void Delete(string name) => File.Delete(FilePath(name));

    public async Task<IResult> ReadAsync(HttpContext context, string name)
    {
        if (LogoAddress.IsValidFileName(name) is false)
        {
            return Results.NotFound();
        }

        FileStream? stream = null;

        try
        {
            stream = new FileStream(FilePath(name), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            var signature = new byte[12];
            var read = await stream.ReadAtLeastAsync(signature, signature.Length, false, context.RequestAborted);

            if (ContentType(name, signature.AsSpan(0, read)) is not { } contentType)
            {
                return Results.NotFound();
            }

            stream.Position = 0;
            context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            var result = Results.Stream(stream, contentType);
            stream = null;

            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Results.NotFound();
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync();
            }
        }
    }

    private string FilePath(string name) => Path.Combine(directory, name);

    private static string? ReadString(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? ContentType(string name, ReadOnlySpan<byte> bytes) => Path.GetExtension(name) switch
    {
        ".png" when bytes.StartsWith<byte>([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]) => "image/png",
        ".jpg" when bytes.StartsWith<byte>([0xff, 0xd8, 0xff]) => "image/jpeg",
        ".webp" when bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) => "image/webp",
        _ => null
    };
}

internal sealed record PlaylistLogoUpload(string Name, byte[] Bytes);
