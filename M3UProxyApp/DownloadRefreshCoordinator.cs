using System.Collections.Concurrent;
using System.Diagnostics;
using DotNetLab.M3UProxy;
using Microsoft.Extensions.Logging;

namespace DotNetLab.M3UProxyApp;

public sealed class DownloadRefreshCoordinator(IReadOnlyCollection<DownloadJob> jobs, TimeSpan maxAge, ILoggerFactory? loggerFactory = null, BrowserOptions? browserOptions = null, bool interactive = true)
{
    private static readonly TimeSpan failedRefreshDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan requestedDownloadTimeout = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim updateLock = new(1, 1);
    private readonly ConcurrentDictionary<DownloadJob, Lazy<Task<bool>>> requestRefreshes = new();
    private readonly ConcurrentDictionary<DownloadJob, long> failedRefreshes = new();

    internal bool IsRefreshing => updateLock.CurrentCount is 0;
    internal Func<DownloadJob, FileTransfer>? TrackTransfer { get; init; }
    internal CancellationToken ApplicationStopping { get; init; }

    public async Task UpdateAsync(CancellationToken cancellationToken)
    {
        if (jobs.Count > 0)
        {
            await UpdateAsync(jobs, interactive, cancellationToken);
        }
    }

    public Task<int> UpdateFileAsync(DownloadJob job, CancellationToken cancellationToken) => UpdateAsync([job], false, cancellationToken);

    internal Task<int> UpdateFileAsync(DownloadJob job, CancellationToken cancellationToken, IProgress<DownloadProgress> progress) => UpdateAsync([job], false, cancellationToken, progress);

    internal Task<bool> UpdateIfStaleAsync(DownloadJob job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (ShouldRefresh(job) is false)
        {
            return Task.FromResult(false);
        }

        var refresh = requestRefreshes.GetOrAdd(job, job => new Lazy<Task<bool>>(() => RefreshRequestedFileAsync(job)));

        return refresh.Value.WaitAsync(cancellationToken);
    }

    internal Task WaitForRequestRefreshesAsync() => Task.WhenAll(requestRefreshes.Values.Where(refresh => refresh.IsValueCreated).Select(refresh => refresh.Value));

    private bool ShouldRefresh(DownloadJob job) => NeedsUpdate(job, DateTime.UtcNow) && (failedRefreshes.TryGetValue(job, out var failedAt) is false || Stopwatch.GetElapsedTime(failedAt) >= failedRefreshDelay);

    private async Task<bool> RefreshRequestedFileAsync(DownloadJob job)
    {
        try
        {
            await updateLock.WaitAsync(ApplicationStopping);

            try
            {
                if (ShouldRefresh(job) is false)
                {
                    return false;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ApplicationStopping);
                timeout.CancelAfter(requestedDownloadTimeout);

                try
                {
                    var result = await DownloadMode.RunAsync([job], timeout.Token, loggerFactory, browserOptions, false, null, TrackTransfer);

                    if (result is 0)
                    {
                        failedRefreshes.TryRemove(job, out _);

                        return true;
                    }
                }
                catch (OperationCanceledException) when (ApplicationStopping.IsCancellationRequested is false && timeout.IsCancellationRequested)
                {
                    loggerFactory?.CreateLogger<DownloadRefreshCoordinator>().LogWarning("Requested download timed out job={Job}", job.Name);
                }

                failedRefreshes[job] = Stopwatch.GetTimestamp();

                return false;
            }
            finally
            {
                updateLock.Release();
            }
        }
        finally
        {
            requestRefreshes.TryRemove(job, out _);
        }
    }

    private async Task<int> UpdateAsync(IReadOnlyCollection<DownloadJob> selectedJobs, bool showProgress, CancellationToken cancellationToken, IProgress<DownloadProgress>? transferProgress = null)
    {
        await updateLock.WaitAsync(cancellationToken);

        try
        {
            return await DownloadMode.RunAsync(selectedJobs, cancellationToken, loggerFactory, browserOptions, showProgress, transferProgress, TrackTransfer);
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
                await DownloadMode.RunAsync(jobs, cancellationToken, loggerFactory, browserOptions, interactive, null, TrackTransfer);

                return true;
            }

            return false;
        }
        finally
        {
            updateLock.Release();
        }
    }

    public bool NeedsUpdate(DateTime utcNow) => jobs.Any(job => NeedsUpdate(job, utcNow));

    private bool NeedsUpdate(DownloadJob job, DateTime utcNow) => File.Exists(job.FilePath) is false || utcNow - File.GetLastWriteTimeUtc(job.FilePath) >= maxAge;
}
