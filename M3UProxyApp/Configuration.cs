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
}

public sealed record ProxyOptions
{
    public string ListenUrl { get; init; } = "http://127.0.0.1:5050";
    public string PublicBaseUrl { get; init; } = "http://127.0.0.1:5050";
    public bool ServeDownloadedFiles { get; init; } = true;
    public int DownloadMaxAgeMinutes { get; init; } = 60;
}

internal sealed record PlaylistOptions
{
    public const string DefaultFolder = "iptv";

    public string Name { get; init; } = string.Empty;
    public string? ServerUrl { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? M3u { get; init; }
    public string? Epg { get; init; }
    public string Folder { get; init; } = DefaultFolder;
}

public sealed record Playlist(string Name, DownloadJob M3u, DownloadJob? Epg);

public sealed record ProxySource(string Name, DownloadJob Playlist, DownloadJob? Epg, Uri UpstreamBaseUri, string Username, string Password);
