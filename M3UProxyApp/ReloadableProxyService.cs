using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using DotNetLab.M3UProxy;
using DotNetLab.M3UProxyApp.Web;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DotNetLab.M3UProxyApp;

internal sealed class ReloadableProxyService(IConfigurationRoot initial, string configurationPath, bool interactive, bool service, IHostApplicationLifetime lifetime) : BackgroundService
{
    private static readonly int[] startupRetryDelaysSeconds = [2, 4, 8, 16, 30, 30, 30];
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ProxyTraffic traffic = new();
    private ExceptionDispatchInfo? failure;

    public static async Task<int> RunAsync(IConfigurationRoot configuration, string configurationPath, bool interactive, bool service, CancellationToken cancellationToken)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
        ServiceHosting.Configure(builder.Services, NullLoggerFactory.Instance);
        builder.Services.AddSingleton(services => new ReloadableProxyService(configuration, configurationPath, interactive, service, services.GetRequiredService<IHostApplicationLifetime>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<ReloadableProxyService>());
        using var host = builder.Build();
        var proxy = host.Services.GetRequiredService<ReloadableProxyService>();
        try
        {
            await host.RunAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (proxy.failure is not null)
        {
            proxy.failure.Throw();
        }

        proxy.failure?.Throw();

        return 0;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken);
        await ready.Task.WaitAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = initial;
        var directory = Path.GetDirectoryName(Path.GetFullPath(configurationPath, AppContext.BaseDirectory))!;
        string? pending = null;
        Exception? reloadFailure = null;
        var startupRetries = 0;

        try
        {
            while (stoppingToken.IsCancellationRequested is false)
            {
                var configuration = active;
                var started = false;

                try
                {
                    if (pending is not null)
                    {
                        using var json = new MemoryStream(Encoding.UTF8.GetBytes(pending));
                        configuration = ApplicationConfiguration.Load(json, directory);
                    }

                    using var logging = ApplicationLogging.Create(configuration);
                    var logger = logging.CreateLogger("DotNetLab.M3UProxyApp.Application");
                    var outcome = pending is not null ? "applied" : reloadFailure is not null ? "restored" : "initial";

                    if (outcome is "initial")
                    {
                        logger.LogInformation("Application starting in Proxy mode service={Service} configuration={ConfigurationPath}", service, configurationPath);
                    }

                    var browser = configuration.GetSection("Browser").Get<BrowserOptions>() ?? new BrowserOptions();
                    logger.LogInformation("Browser configured channel={Channel} executable_path={ExecutablePath}", browser.Channel, browser.ExecutablePath ?? "automatic");
                    try
                    {
                        pending = await RunInstanceAsync(configuration, logging, outcome, OnStarted, stoppingToken);
                    }
                    catch (SocketException exception) when (service && started is false && outcome is "initial" && exception.SocketErrorCode is SocketError.AddressNotAvailable && startupRetries < startupRetryDelaysSeconds.Length && stoppingToken.IsCancellationRequested is false)
                    {
                        var delaySeconds = startupRetryDelaysSeconds[startupRetries++];
                        logger.LogWarning("Proxy listen address {ListenUrl} is unavailable; retrying in {DelaySeconds}s ({Retry}/{MaxRetries})", configuration["Proxy:ListenUrl"], delaySeconds, startupRetries, startupRetryDelaysSeconds.Length);
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
                        continue;
                    }

                    if (pending is null)
                    {
                        logger.LogInformation("Application stopped");
                        break;
                    }

                    void OnStarted()
                    {
                        started = true;

                        if (ReferenceEquals(configuration, active) is false)
                        {
                            DisposeReloadedConfiguration(active);
                            active = configuration;
                            logger.LogInformation("Settings reloaded");
                        }
                        else if (reloadFailure is not null)
                        {
                            logger.LogWarning("Settings reload failed ({FailureType}); previous settings restored", reloadFailure.GetType().Name);
                            reloadFailure = null;
                        }

                        ready.TrySetResult();
                    }
                }
                catch (Exception exception) when (started is false && pending is not null && stoppingToken.IsCancellationRequested is false)
                {
                    pending = null;
                    reloadFailure = exception;
                }
                finally
                {
                    if (ReferenceEquals(configuration, active) is false)
                    {
                        DisposeReloadedConfiguration(configuration);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            ready.TrySetCanceled(stoppingToken);
        }
        catch (Exception exception)
        {
            failure = ExceptionDispatchInfo.Capture(exception);
            ready.TrySetException(exception);
        }
        finally
        {
            DisposeReloadedConfiguration(active);
            lifetime.StopApplication();
        }
    }

    private async Task<string?> RunInstanceAsync(IConfigurationRoot configuration, ILoggerFactory logging, string outcome, Action started, CancellationToken stoppingToken)
    {
        using var instanceStopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var reload = new SettingsReloadSignal(outcome);
        var instance = ProxyMode.RunInstanceAsync(configuration, instanceStopping.Token, logging, interactive, service, configurationPath, reload, started, traffic);

        if (await Task.WhenAny(instance, reload.Requested) == instance)
        {
            await instance;

            return null;
        }

        var requested = await reload.Requested;
        await instanceStopping.CancelAsync();

        try
        {
            await instance;
        }
        catch (OperationCanceledException) when (instanceStopping.IsCancellationRequested)
        {
        }

        return requested;
    }

    private void DisposeReloadedConfiguration(IConfigurationRoot configuration)
    {
        if (ReferenceEquals(configuration, initial) is false)
        {
            ((IDisposable)configuration).Dispose();
        }
    }
}
