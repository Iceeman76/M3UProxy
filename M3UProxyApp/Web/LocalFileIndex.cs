using System.Collections.Concurrent;
using System.Xml;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class LocalFileIndex<T>(Func<ProxySource, string, DateTimeOffset, CancellationToken, Task<LocalFileSnapshot<T>>> read, CancellationToken stopping) where T : class
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<ProxySource, LoadState> states = new();

    public T? Get(ProxySource source, string path, DateTimeOffset now)
    {
        var stamp = ReadStamp(path);
        var state = states.GetOrAdd(source, _ => new LoadState());

        lock (state)
        {
            if (stamp is not { } current)
            {
                state.Snapshot = null;
                state.Stamp = null;

                return null;
            }

            if (state.Stamp == current && state.Snapshot is { } snapshot && snapshot.ValidUntil > now)
            {
                return snapshot.Value;
            }

            if (state.Loading is false && stopping.IsCancellationRequested is false && (state.FailedStamp != current || state.RetryAt <= now))
            {
                state.Loading = true;
                _ = Task.Run(() => LoadAsync(state, source, path, current, now));
            }

            return null;
        }
    }

    private static FileStamp? ReadStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);

            return file.Exists ? new FileStamp(file.LastWriteTimeUtc, file.Length) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task LoadAsync(LoadState state, ProxySource source, string path, FileStamp stamp, DateTimeOffset now)
    {
        try
        {
            var snapshot = await read(source, path, now, stopping);

            lock (state)
            {
                state.Stamp = stamp;
                state.Snapshot = snapshot;
                state.FailedStamp = null;
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
        {
            lock (state)
            {
                state.FailedStamp = stamp;
                state.RetryAt = DateTimeOffset.UtcNow + RetryDelay;
            }
        }
        finally
        {
            lock (state)
            {
                state.Loading = false;
            }
        }
    }

    private readonly record struct FileStamp(DateTime Modified, long Length);

    private sealed class LoadState
    {
        public LocalFileSnapshot<T>? Snapshot { get; set; }
        public FileStamp? Stamp { get; set; }
        public FileStamp? FailedStamp { get; set; }
        public DateTimeOffset RetryAt { get; set; }
        public bool Loading { get; set; }
    }
}

internal sealed record LocalFileSnapshot<T>(T Value, DateTimeOffset ValidUntil);
