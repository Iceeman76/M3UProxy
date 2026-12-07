using DotNetLab.M3UProxyApp;
using NUnit.Framework;

namespace DotNetLab.M3UProxy.Tests;

public sealed class ProxyConfigurationTests
{
    [Test]
    public void Create_RejectsEmptySourceList()
    {
        AssertInvalidOperation(() => ProxySourceFactory.Create([]), "No playlists");
    }

    [Test]
    public void Create_RejectsPlaylistWithoutCredentials()
    {
        var playlist = new DownloadJob { Name = "Playlist", Url = "http://provider.example/get.php?type=m3u_plus", FilePath = "playlist.m3u" };

        AssertInvalidOperation(() => ProxySourceFactory.Create([new("Example", playlist, null)]), "username and password");
    }

    [Test]
    public void Create_RejectsDuplicateCredentials()
    {
        var first = new Playlist("First", ProxyTestFactory.CreatePlaylist("First playlist", host: "first.example"), null);
        var second = new Playlist("Second", ProxyTestFactory.CreatePlaylist("Second playlist", host: "second.example"), null);

        AssertInvalidOperation(() => ProxySourceFactory.Create([first, second]), "unique upstream username and password");
    }

    [Test]
    public void Create_BindsPlaylistEpgAndCredentials()
    {
        var playlist = ProxyTestFactory.CreatePlaylist();
        var epg = ProxyTestFactory.CreateEpg();

        var source = ProxySourceFactory.Create([new("Example", playlist, epg)]).Single();

        Assert.Multiple(() =>
        {
            Assert.That(source.Name, Is.EqualTo("Example"));
            Assert.That(source.Playlist, Is.SameAs(playlist));
            Assert.That(source.Epg, Is.SameAs(epg));
            Assert.That(source.UpstreamBaseUri, Is.EqualTo(new Uri("http://provider.example:8080")));
            Assert.That(source.Username, Is.EqualTo("user"));
            Assert.That(source.Password, Is.EqualTo("password"));
        });
    }

    [Test]
    public void ValidateBaseUri_AcceptsHttpRootAddress()
    {
        var result = ProxySourceFactory.ValidateBaseUri("http://127.0.0.1:5050", "setting");

        Assert.That(result, Is.EqualTo(new Uri("http://127.0.0.1:5050")));
    }

    [TestCase("ftp://127.0.0.1:5050")]
    [TestCase("not-a-url")]
    public void ValidateBaseUri_RejectsInvalidAddress(string value)
    {
        Assert.That(() => ProxySourceFactory.ValidateBaseUri(value, "setting"), Throws.TypeOf<InvalidOperationException>());
    }

    [Test]
    public void ValidateBaseUri_RejectsPath()
    {
        AssertInvalidOperation(() => ProxySourceFactory.ValidateBaseUri("http://127.0.0.1:5050/proxy", "setting"), "cannot contain a path");
    }

    private static void AssertInvalidOperation(Action action, string expectedMessage) => Assert.That(action, Throws.TypeOf<InvalidOperationException>().With.Message.Contains(expectedMessage));
}
