using Spectre.Console;

namespace DotNetLab.M3UProxyApp;

public static class ApplicationModeSelector
{
    private const string DownloadLabel = "Download M3U files";
    private const string ProxyLabel = "Start proxy";
    private const string RegisterServiceLabel = "Register as Windows service";

    public static ApplicationMode Select(IEnumerable<string> arguments)
    {
        return arguments.FirstOrDefault()?.ToLowerInvariant() switch
        {
            "download" or "--download" => ApplicationMode.Download,
            "proxy" or "--proxy" => ApplicationMode.Proxy,
            null => Prompt(),
            _ => throw new ArgumentException("Use '--download' or '--proxy' as the command-line argument.")
        };
    }

    private static ApplicationMode Prompt()
    {
        var prompt = new SelectionPrompt<string>().Title("What do you want to do?").AddChoices(DownloadLabel, ProxyLabel);

        if (OperatingSystem.IsWindows())
        {
            prompt.AddChoices(RegisterServiceLabel);
        }

        return AnsiConsole.Prompt(prompt) switch
        {
            DownloadLabel => ApplicationMode.Download,
            RegisterServiceLabel => ApplicationMode.RegisterWindowsService,
            _ => ApplicationMode.Proxy
        };
    }
}
