using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PuppeteerSharp;

namespace DotNetLab.M3UProxy;

public sealed class ChromeContentResponse(IBrowserContext context, ICDPSession cdpSession, string streamHandle, int statusCode, IReadOnlyDictionary<string, string> headers) : IAsyncDisposable
{
    private const int ChunkSize = 64 * 1024;
    private bool isComplete;

    public int StatusCode { get; } = statusCode;
    public IReadOnlyDictionary<string, string> Headers { get; } = headers;

    public async Task<byte[]> ReadChunkAsync(CancellationToken cancellationToken = default)
    {
        while (isComplete is false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var readResult = await ReadAsync().WaitAsync(cancellationToken);
            isComplete = readResult.GetProperty("eof").GetBoolean();
            var content = GetContent(readResult);

            if (content.Length > 0)
            {
                return content;
            }
        }

        return [];
    }

    public Task CopyToAsync(Stream destination, CancellationToken cancellationToken = default) => CopyToAsync(destination, cancellationToken, null);

    public async Task CopyToAsync(Stream destination, CancellationToken cancellationToken, IProgress<DownloadProgress>? progress)
    {
        var totalBytes = progress is not null ? GetUncompressedContentLength() : null;
        var bytesReceived = 0L;
        var started = Stopwatch.GetTimestamp();
        var lastReport = TimeSpan.Zero;
        progress?.Report(new DownloadProgress(0, totalBytes, 0));

        while (true)
        {
            var bytes = await ReadChunkAsync(cancellationToken);

            if (bytes.Length is 0)
            {
                progress?.Report(new DownloadProgress(bytesReceived, totalBytes, bytesReceived / Math.Max(Stopwatch.GetElapsedTime(started).TotalSeconds, 0.001)));

                return;
            }

            await destination.WriteAsync(bytes, cancellationToken);

            if (progress is not null)
            {
                bytesReceived += bytes.Length;
                var elapsed = Stopwatch.GetElapsedTime(started);

                if (bytesReceived == bytes.Length || elapsed - lastReport >= TimeSpan.FromSeconds(1))
                {
                    progress.Report(new DownloadProgress(bytesReceived, totalBytes, bytesReceived / Math.Max(elapsed.TotalSeconds, 0.001)));
                    lastReport = elapsed;
                }
            }
        }
    }

    public Task<byte[]> ReadAllBytesAsync(CancellationToken cancellationToken = default) => ReadAllBytesAsync(cancellationToken, null);

    public async Task<byte[]> ReadAllBytesAsync(CancellationToken cancellationToken, IProgress<DownloadProgress>? progress)
    {
        await using var content = new MemoryStream();
        await CopyToAsync(content, cancellationToken, progress);

        return content.ToArray();
    }

    private long? GetUncompressedContentLength()
    {
        if (Headers.TryGetValue("content-encoding", out var encoding) && encoding.Equals("identity", StringComparison.OrdinalIgnoreCase) is false)
        {
            return null;
        }

        return Headers.TryGetValue("content-length", out var contentLength) && long.TryParse(contentLength, out var length) && length >= 0 ? length : null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await cdpSession.SendAsync("IO.close", new Dictionary<string, object> { ["handle"] = streamHandle }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception) when (exception is PuppeteerException or TimeoutException)
        {
        }
        finally
        {
            await context.DisposeAsync();
        }
    }

    private async Task<JsonElement> ReadAsync()
    {
        var response = await cdpSession.SendAsync("IO.read", new Dictionary<string, object> { ["handle"] = streamHandle, ["size"] = ChunkSize });

        return response ?? throw new IOException("Chrome returned an invalid stream response.");
    }

    private static byte[] GetContent(JsonElement readResult)
    {
        var content = readResult.GetProperty("data").GetString() ?? string.Empty;
        var isBase64 = readResult.TryGetProperty("base64Encoded", out var base64Property) && base64Property.GetBoolean();

        return isBase64 ? Convert.FromBase64String(content) : Encoding.UTF8.GetBytes(content);
    }
}
