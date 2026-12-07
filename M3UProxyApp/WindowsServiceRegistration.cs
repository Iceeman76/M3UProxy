using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace DotNetLab.M3UProxyApp;

[SupportedOSPlatform("windows")]
internal static class WindowsServiceRegistration
{
    private const string DisplayName = "M3U Proxy";
    private const int AccessDenied = 5;
    private const int ServiceDoesNotExist = 1060;
    private const int ServiceExists = 1073;
    private const int ElevationCancelled = 1223;

    public static async Task<int> RunAsync(string configurationPath)
    {
        if (IsRegistered())
        {
            return AlreadyRegistered();
        }

        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Could not locate the running executable.");
        var assembly = Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(AppContext.BaseDirectory, $"{typeof(WindowsServiceRegistration).Assembly.GetName().Name}.dll")
            : null;
        var command = CreateServiceCommand(executable, assembly, configurationPath);
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "sc.exe"),
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        foreach (var argument in new[] { "create", ServiceHosting.WindowsServiceName, "binPath=", command, "start=", "auto", "obj=", $@"NT SERVICE\{ServiceHosting.WindowsServiceName}", "DisplayName=", DisplayName })
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var registration = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start Windows service registration.");
            await registration.WaitForExitAsync();

            if (registration.ExitCode is 0)
            {
                Console.WriteLine($"Registered {DisplayName} with automatic startup. Start it from Windows Services when ready.");

                return 0;
            }

            if (registration.ExitCode is ServiceExists)
            {
                return AlreadyRegistered();
            }

            Console.Error.WriteLine($"Could not register the Windows service ({registration.ExitCode}). {new Win32Exception(registration.ExitCode).Message}");

            return 1;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode is ElevationCancelled)
        {
            Console.WriteLine("Windows service registration was cancelled.");

            return 1;
        }
    }

    private static bool IsRegistered()
    {
        using var service = new ServiceController(ServiceHosting.WindowsServiceName);

        try
        {
            _ = service.Status;

            return true;
        }
        catch (InvalidOperationException exception) when (exception.InnerException is Win32Exception { NativeErrorCode: ServiceDoesNotExist or AccessDenied })
        {
            return false;
        }
    }

    private static int AlreadyRegistered()
    {
        Console.WriteLine($"The Windows service {ServiceHosting.WindowsServiceName} is already registered.");

        return 0;
    }

    private static string CreateServiceCommand(string executable, string? assembly, string configurationPath)
    {
        var program = assembly is null ? $"\"{executable}\"" : $"\"{executable}\" \"{assembly}\"";
        var fullConfigurationPath = Path.GetFullPath(configurationPath, AppContext.BaseDirectory);

        return $"{program} --service --proxy --config \"{fullConfigurationPath}\"";
    }
}
