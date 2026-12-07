using Microsoft.AspNetCore.Http;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class SettingsReloadSignal(string outcome)
{
    private readonly TaskCompletionSource<string> request = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int pending;

    public string InstanceId { get; } = Guid.NewGuid().ToString("N");
    public string Outcome { get; } = outcome;
    public Task<string> Requested => request.Task;

    public bool TryRequest(HttpResponse response, string configuration)
    {
        if (Interlocked.CompareExchange(ref pending, 1, 0) is not 0)
        {
            return false;
        }

        response.Headers["X-M3UProxy-Instance"] = InstanceId;
        response.OnCompleted(() =>
        {
            request.TrySetResult(configuration);

            return Task.CompletedTask;
        });

        return true;
    }
}
