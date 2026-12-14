using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;

namespace DotNetLab.M3UProxy;

public sealed class UpstreamServerPool(Uri primary, IReadOnlyList<Uri> backups)
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);
    private readonly long[] failedAt = new long[backups.Count + 1];

    public IReadOnlyList<Uri> Origins { get; } = [primary, .. backups];

    public int? PreferredIndex => Enumerable.Range(0, Origins.Count).Where(IsAvailable).Select(index => (int?)index).FirstOrDefault();

    internal async Task<ChromeContentResponse> OpenAsync(ChromeContentClient client, Uri request, IReadOnlyDictionary<string, string>? headers, ILogger? logger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request.UserInfo.Length > 0 || Uri.Compare(request, Origins[0], UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) is not 0)
        {
            return await client.OpenAsync(request.AbsoluteUri, headers, cancellationToken);
        }

        var candidates = Enumerable.Range(0, Origins.Count).Where(IsAvailable).ToArray();

        for (var candidate = 0; candidate < candidates.Length; candidate++)
        {
            var index = candidates[candidate];
            var last = candidate == candidates.Length - 1;
            var origin = Origins[index];
            var address = new UriBuilder(request) { Scheme = origin.Scheme, Host = origin.Host, Port = origin.Port }.Uri;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AttemptTimeout);
            ChromeContentResponse response;

            try
            {
                response = await client.OpenAsync(address.AbsoluteUri, headers, timeout.Token);
            }
            catch (Exception exception) when (cancellationToken.IsCancellationRequested is false && (exception is IOException or HttpRequestException or TimeoutException or PuppeteerException || exception is OperationCanceledException && timeout.IsCancellationRequested))
            {
                MarkUnavailable(index, exception is OperationCanceledException ? "timeout" : exception.GetType().Name, logger);

                if (last)
                {
                    if (exception is OperationCanceledException)
                    {
                        throw new TimeoutException("The upstream server timed out before sending response headers.", exception);
                    }

                    throw;
                }

                continue;
            }

            if (IsAvailabilityError(response.StatusCode) is false || response.Headers.ContainsKey("retry-after"))
            {
                return response;
            }

            MarkUnavailable(index, $"HTTP {response.StatusCode}", logger);

            if (last)
            {
                return response;
            }

            await response.DisposeAsync();
        }

        throw new HttpRequestException("All configured upstream servers are temporarily unavailable.");
    }

    private bool IsAvailable(int index)
    {
        var failure = Volatile.Read(ref failedAt[index]);

        return failure is 0 || Stopwatch.GetElapsedTime(failure) >= RetryDelay;
    }

    private void MarkUnavailable(int index, string reason, ILogger? logger)
    {
        var previous = Interlocked.Exchange(ref failedAt[index], Stopwatch.GetTimestamp());

        if (previous is 0 || Stopwatch.GetElapsedTime(previous) >= RetryDelay)
        {
            logger?.LogWarning("Upstream server temporarily unavailable server={Server} reason={Reason} retry_seconds={RetrySeconds}", Origins[index].GetLeftPart(UriPartial.Authority), reason, (int)RetryDelay.TotalSeconds);
        }
    }

    private static bool IsAvailabilityError(int status) => status is 408 or 500 or 502 or 503 or 504;
}
