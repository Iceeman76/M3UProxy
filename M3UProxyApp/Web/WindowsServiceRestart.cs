using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace DotNetLab.M3UProxyApp.Web;

internal sealed class WindowsServiceRestart(ILogger<WindowsServiceRestart> logger)
{
    public const string ProcessHeader = "X-M3UProxy-Service-Instance";
    public static string ProcessInstance { get; } = Guid.NewGuid().ToString("N");

    private const int AccessDenied = 5;
    private const uint ConnectToServiceManager = 0x0001;
    private const uint QueryServiceStatus = 0x0004;
    private const uint StartService = 0x0010;
    private const uint StopService = 0x0020;
    private const uint AcceptStop = 0x0001;
    private int pending;

    [SupportedOSPlatform("windows")]
    public IResult Request(HttpContext context)
    {
        if (SettingsEditor.CheckRequest(context, "service") is { } rejection)
        {
            return rejection;
        }

        if (SettingsEditor.IsLocalConnection(context) is false)
        {
            return Results.Text("Open the web interface on the server itself to restart the service.", statusCode: StatusCodes.Status403Forbidden);
        }

        if (Interlocked.CompareExchange(ref pending, 1, 0) is not 0)
        {
            return Results.Text("A service restart is already pending.", statusCode: StatusCodes.Status409Conflict);
        }

        var queued = false;

        try
        {
            if (GetStatusError() is { } error)
            {
                return Results.Text(error, statusCode: StatusCodes.Status409Conflict);
            }

            var helper = Process.Start(CreateStartInfo()) ?? throw new InvalidOperationException("The service restart helper could not be started.");
            context.Response.Headers[ProcessHeader] = ProcessInstance;
            context.Response.OnCompleted(() =>
            {
                _ = SignalRestartAsync(helper);

                return Task.CompletedTask;
            });
            queued = true;

            return Results.Text("Windows service restart requested.", statusCode: StatusCodes.Status202Accepted);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode is AccessDenied)
        {
            logger.LogWarning(exception, "The app account could not access the Windows service or restart helper");

            return Results.Text("The app account needs permission to start and stop the Windows service.", statusCode: StatusCodes.Status403Forbidden);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            logger.LogWarning(exception, "Could not request a Windows service restart");

            return Results.Text("Could not request a restart. See the M3U Proxy log for details.", statusCode: StatusCodes.Status500InternalServerError);
        }
        finally
        {
            if (queued is false)
            {
                Volatile.Write(ref pending, 0);
            }
        }
    }

    private async Task SignalRestartAsync(Process helper)
    {
        using (helper)
        {
            try
            {
                logger.LogInformation("Windows service restart requested from Settings");
                await helper.StandardInput.WriteLineAsync("restart");
                helper.StandardInput.Close();
                await helper.WaitForExitAsync();

                if (helper.ExitCode is not 0)
                {
                    logger.LogWarning("Windows service restart helper exited with status {ExitCode}", helper.ExitCode);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception)
            {
                logger.LogWarning(exception, "Could not signal the Windows service restart helper");
            }
            finally
            {
                Volatile.Write(ref pending, 0);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? GetStatusError()
    {
        using var manager = OpenSCManager(null, null, ConnectToServiceManager);

        if (manager.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        using var service = OpenService(manager, ServiceHosting.WindowsServiceName, QueryServiceStatus | StartService | StopService);

        if (service.IsInvalid || QueryServiceStatusEx(service, 0, out var status, (uint)Marshal.SizeOf<ServiceStatus>(), out _) is false)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        if (status.ProcessId != Environment.ProcessId || status.State != (uint)ServiceControllerStatus.Running || (status.ControlsAccepted & AcceptStop) is 0)
        {
            return "The Windows service is not ready to restart.";
        }

        using var controller = new ServiceController(ServiceHosting.WindowsServiceName);

        return controller.StartType is ServiceStartMode.Disabled ? "Enable the Windows service before restarting it." : null;
    }

    private static ProcessStartInfo CreateStartInfo()
    {
        var systemDirectory = Environment.SystemDirectory;
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            WorkingDirectory = systemDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true
        };
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            if ([Console]::ReadLine() -ne 'restart') { exit }
            $service = Get-Service -Name '{{ServiceHosting.WindowsServiceName}}'
            try {
                Stop-Service -InputObject $service -NoWait
                $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
                $service.Start()
                $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
            } finally {
                $service.Dispose()
            }
            """;

        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", script })
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int infoLevel, out ServiceStatus status, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint State;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
}
