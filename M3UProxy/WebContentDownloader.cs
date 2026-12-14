using Microsoft.Extensions.Logging;
using PuppeteerSharp;

namespace DotNetLab.M3UProxy;

public sealed class WebContentDownloader(BrowserOptions? browserOptions = null, ILogger? logger = null)
{
    private const int MaxAttempts = 3;

    public Task DownloadAsync(string url, string filePath, CancellationToken cancellationToken = default, IProgress<DownloadProgress>? progress = null) =>
        DownloadAsync(url, filePath, cancellationToken, progress, null);

    public async Task DownloadAsync(string url, string filePath, CancellationToken cancellationToken, IProgress<DownloadProgress>? progress, UpstreamServerPool? servers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var targetPath = Path.GetFullPath(filePath);
        var targetDirectory = Path.GetDirectoryName(targetPath) ?? throw new InvalidOperationException("The target path does not contain a directory.");
        Directory.CreateDirectory(targetDirectory);
        var temporaryPath = targetPath + ".download";
        await using var client = new ChromeContentClient(browserOptions, logger);

        try
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    await DownloadAsync(client, new Uri(url), temporaryPath, servers, cancellationToken, progress);
                    File.Move(temporaryPath, targetPath, overwrite: true);

                    return;
                }
                catch (Exception exception) when (attempt < MaxAttempts && (exception is PuppeteerException or IOException || exception is HttpRequestException httpError && servers is null && (httpError.StatusCode is null || (int)httpError.StatusCode >= 500)))
                {
                    File.Delete(temporaryPath);
                    progress?.Report(new DownloadProgress(0, null, 0));
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                }
            }
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static async Task DownloadAsync(ChromeContentClient client, Uri url, string temporaryPath, UpstreamServerPool? servers, CancellationToken cancellationToken, IProgress<DownloadProgress>? progress)
    {
        await using var response = await client.OpenAsync(url, servers, cancellationToken: cancellationToken);

        if (response.StatusCode is < 200 or >= 300)
        {
            throw new HttpRequestException($"The server returned HTTP {response.StatusCode}.", null, (System.Net.HttpStatusCode)response.StatusCode);
        }

        await using var destination = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        await response.CopyToAsync(destination, cancellationToken, progress);
    }
}

public sealed record DownloadProgress(long BytesReceived, long? TotalBytes, double BytesPerSecond);
