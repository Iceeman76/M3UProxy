using DotNetLab.M3UProxy;

namespace DotNetLab.M3UProxyApp;

public sealed record FileLogOptions
{
    public bool Enabled { get; init; }
    public string Path { get; init; } = "logs/m3uproxy.log";
    public long MaxFileSizeBytes { get; init; } = 10 * 1024 * 1024;
    public int RetainedFileCount { get; init; } = 7;
}

public sealed record DownloadJob
{
    public string Name { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    internal UpstreamServerPool? Servers { get; init; }
}

public sealed record ProxyOptions
{
    public string ListenUrl { get; init; } = "http://127.0.0.1:5050";
    public string PublicBaseUrl { get; init; } = "http://127.0.0.1:5050";
    public bool ServeDownloadedFiles { get; init; } = true;
    public int DownloadMaxAgeMinutes { get; init; } = 60;
    public MetadataCacheOptions MetadataCache { get; init; } = new();
}

public sealed record MetadataCacheOptions
{
    internal const string DefaultFolder = "cache";

    public bool Enabled { get; init; } = true;
    public string? Folder { get; init; }
    public int MaxSizeMiB { get; init; } = 32;
    public int MaxAgeMinutes { get; init; } = 15;

    internal void Validate()
    {
        if (MaxSizeMiB is < 1 or > 1024)
        {
            throw new InvalidOperationException("Proxy:MetadataCache:MaxSizeMiB must be between 1 and 1024.");
        }

        if (MaxAgeMinutes is < 1)
        {
            throw new InvalidOperationException("Proxy:MetadataCache:MaxAgeMinutes must be at least 1.");
        }
    }
}

internal sealed record PlaylistOptions
{
    public const string DefaultFolder = "iptv";

    public string Name { get; init; } = string.Empty;
    public string? LogoUrl { get; init; }
    public string? LogoFile { get; init; }
    public string? ServerUrl { get; init; }
    public string? MovieFolder { get; init; }
    public bool UseTmdb { get; init; } = true;
    public string[] BackupServerUrls { get; init; } = [];
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? M3u { get; init; }
    public string? Epg { get; init; }
    public string Folder { get; init; } = DefaultFolder;
    public int VodInfoIntervalMilliseconds { get; init; }
    public int? VodInfoCacheMinutes { get; init; }
    public int VodInfoCooldownSeconds { get; init; } = 60;
}

public sealed record Playlist(string Name, DownloadJob M3u, DownloadJob? Epg)
{
    internal string? LogoUrl { get; init; }
    internal string? LogoFile { get; init; }
    internal VodInfoOptions VodInfo { get; init; } = new();
}

public sealed record ProxySource(string Name, DownloadJob Playlist, DownloadJob? Epg, Uri UpstreamBaseUri, string Username, string Password)
{
    internal string? LogoUrl { get; init; }
    internal string? LogoFile { get; init; }
    internal VodInfoOptions VodInfo { get; init; } = new();
    internal UpstreamServerPool? Servers => Playlist.Servers;
    internal IReadOnlyList<Uri> ServerUrls => Servers?.Origins ?? [UpstreamBaseUri];
}

internal sealed record VodInfoOptions(int IntervalMilliseconds = 0, int? CacheMinutes = null, int CooldownSeconds = 60);
