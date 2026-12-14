using System.Reflection;

namespace DotNetLab.M3UProxyApp;

internal static class AppVersion
{
    private static readonly Assembly assembly = typeof(AppVersion).Assembly;

    public static string Full { get; } = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    public static string Display { get; } = $"Version {Full.Split('+', 2)[0]} · Build {assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key is "BuildNumber").Value}";
}
