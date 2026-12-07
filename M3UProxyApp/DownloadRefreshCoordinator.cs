using DotNetLab.M3UProxy;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp;

public sealed class DownloadRefreshCoordinator(IReadOnlyCollection<DownloadJob> jobs, TimeSpan maxAge, ILoggerFactory? loggerFactory = null, BrowserOptions? browserOptions = null, bool interactive = true)
{
    private readonly SemaphoreSlim updateLock = new(1, 1);

    internal bool IsRefreshing => updateLock.CurrentCount is 0;

    public async Task UpdateAsync(CancellationToken cancellationToken)
    {
        if (jobs.Count > 0)
        {
            await UpdateAsync(jobs, interactive, cancellationToken);
        }
    }

    public Task<int> UpdateFileAsync(DownloadJob job, CancellationToken cancellationToken) => UpdateAsync([job], false, cancellationToken);

    internal Task<int> UpdateFileAsync(DownloadJob job, CancellationToken cancellationToken, IProgress<DownloadProgress> progress) => UpdateAsync([job], false, cancellationToken, progress);

    private async Task<int> UpdateAsync(IReadOnlyCollection<DownloadJob> selectedJobs, bool showProgress, CancellationToken cancellationToken, IProgress<DownloadProgress>? transferProgress = null)
    {
        await updateLock.WaitAsync(cancellationToken);

        try
        {
            return await DownloadMode.RunAsync(selectedJobs, cancellationToken, loggerFactory, browserOptions, showProgress, transferProgress);
        }
        finally
        {
            updateLock.Release();
        }
    }

    public async Task<bool> UpdateIfStaleAsync(CancellationToken cancellationToken)
    {
        if (NeedsUpdate(DateTime.UtcNow) is false)
        {
            return false;
        }

        await updateLock.WaitAsync(cancellationToken);

        try
        {
            if (NeedsUpdate(DateTime.UtcNow))
            {
                await DownloadMode.RunAsync(jobs, cancellationToken, loggerFactory, browserOptions, interactive);

                return true;
            }

            return false;
        }
        finally
        {
            updateLock.Release();
        }
    }

    public bool NeedsUpdate(DateTime utcNow) => jobs.Any(job => File.Exists(job.FilePath) is false || utcNow - File.GetLastWriteTimeUtc(job.FilePath) >= maxAge);
}
