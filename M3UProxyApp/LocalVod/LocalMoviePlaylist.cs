namespace DotNetLab.M3UProxyApp.LocalVod;

internal sealed record LocalMoviePlaylist(string Name, string MovieFolder, string Username, string Password, bool UseTmdb)
{
    public const string DefaultCredential = "local";
}
