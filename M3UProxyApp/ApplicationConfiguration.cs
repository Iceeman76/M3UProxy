using Microsoft.Extensions.Configuration;

namespace DotNetLab.M3UProxyApp;

public static class ApplicationConfiguration
{
    public static IConfigurationRoot Load(string configurationPath)
    {
        var fullPath = Path.GetFullPath(configurationPath, AppContext.BaseDirectory);
        var directory = Path.GetDirectoryName(fullPath)!;
        var configuration = new ConfigurationBuilder().SetBasePath(directory).AddJsonFile(Path.GetFileName(fullPath), optional: false, reloadOnChange: false).Build();

        return ResolvePaths(configuration, directory);
    }

    internal static IConfigurationRoot Load(Stream json, string directory) => ResolvePaths(new ConfigurationBuilder().AddJsonStream(json).Build(), directory);

    private static IConfigurationRoot ResolvePaths(IConfigurationRoot configuration, string directory)
    {
        var paths = new Dictionary<string, string?>();

        foreach (var playlist in configuration.GetSection("Playlists").GetChildren())
        {
            var folder = playlist.GetSection("Folder");
            paths[folder.Path] = PlaylistConfiguration.ResolveFolder(folder.Value, directory);
        }

        ResolvePath(configuration.GetSection("Browser:ExecutablePath"), directory, paths);
        paths["Proxy:MetadataCache:Folder"] = ResolveMetadataCacheFolder(configuration["Proxy:MetadataCache:Folder"], directory);
        paths["Logging:File:Path"] = Path.GetFullPath(configuration["Logging:File:Path"] ?? "logs/m3uproxy.log", directory);

        foreach (var path in paths)
        {
            configuration[path.Key] = path.Value;
        }

        return configuration;
    }

    internal static string ResolveMetadataCacheFolder(string? folder, string directory) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(folder) ? MetadataCacheOptions.DefaultFolder : folder, directory);

    private static void ResolvePath(IConfigurationSection setting, string directory, IDictionary<string, string?> paths)
    {
        if (string.IsNullOrWhiteSpace(setting.Value) is false)
        {
            paths[setting.Path] = Path.GetFullPath(setting.Value, directory);
        }
    }
}
