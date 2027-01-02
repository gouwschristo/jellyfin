using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Server.Android;
using Xunit;

namespace Jellyfin.Server.Tests.Android;

public class SmbLinksTests
{
    private const string Key = "key";

    [Fact]
    public void IsValidSignature_SignedFile_ReturnsTrue()
        => Assert.True(SmbLinks.IsValidSignature(SmbLinks.Sign(Key, "share", "Movies/Ünï & co.mkv"), Key, "share", "Movies/Ünï & co.mkv"));

    [Theory]
    [InlineData("share", "Movies/b.mkv", Key)]
    [InlineData("other", "Movies/a.mkv", Key)]
    [InlineData("share", "Movies/a.mkv", "other key")]
    [InlineData("share", "Movies/a.mkv", "")]
    public void IsValidSignature_AlteredLink_ReturnsFalse(string shareId, string path, string key)
        => Assert.False(SmbLinks.IsValidSignature(SmbLinks.Sign(Key, "share", "Movies/a.mkv"), key, shareId, path));

    [Theory]
    [InlineData("")]
    [InlineData("nonsense")]
    public void IsValidSignature_MalformedSignature_ReturnsFalse(string signature)
        => Assert.False(SmbLinks.IsValidSignature(signature, Key, "share", "Movies/a.mkv"));

    [Theory]
    [InlineData("Movies/a.MKV", true)]
    [InlineData("Documents/taxes.pdf", false)]
    [InlineData("noextension", false)]
    public void IsMediaFile_ReturnsExpected(string path, bool expected)
        => Assert.Equal(expected, SmbLinks.IsMediaFile(path));

    [Theory]
    [InlineData("Music", true)]
    [InlineData("music", true)]
    [InlineData("Photos/Old", true)]
    [InlineData("Videos", true)]
    [InlineData("Music Videos", false)]
    [InlineData("Movies/Music", false)]
    [InlineData("Photos", false)]
    public void IsExcluded_MatchesWholeFolderOnly(string path, bool expected)
        => Assert.Equal(expected, SmbLinks.IsExcluded(path, "Media", SmbLinks.ParseFolders(@" Music, \Photos\Old\ ,, /Media/Videos/")));

    [Fact]
    public void WithBaseUrl_GatewayLink_ReplacesOnlyTheAddress()
    {
        var stored = SmbLinks.Create(Key, "share", "Movies/http://a/smb & b.mkv", 8097);

        Assert.StartsWith("http://127.0.0.1:8097/smb/", stored, StringComparison.Ordinal);
        Assert.Equal(stored.Replace("127.0.0.1:8097", "10.0.0.5:8100", StringComparison.Ordinal), SmbLinks.WithBaseUrl(stored, "http://10.0.0.5:8100"));
    }

    [Theory]
    [InlineData("https://example.test/audio.flac")]
    [InlineData("http://192.168.0.5:8097/smb/short/share?path=a.mkv")]
    [InlineData("rtsp://camera/smb/stream")]
    public void WithBaseUrl_OtherUrl_IsUnchanged(string url)
        => Assert.Equal(url, SmbLinks.WithBaseUrl(url, "http://10.0.0.5:8100"));

    [Fact]
    public void Write_OnlyAddressChanged_KeepsModificationTime()
    {
        var directory = Directory.CreateTempSubdirectory("jellyfin-strm-");
        try
        {
            var file = Path.Combine(directory.FullName, "a.strm");
            var time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var link = SmbLinks.Create(Key, "share", "a.mkv", 8097);
            Assert.True(SmbLinks.Write(file, SmbLinks.WithBaseUrl(link, "http://192.168.0.5:8097")));
            File.SetLastWriteTimeUtc(file, time);

            Assert.False(SmbLinks.Write(file, link));
            Assert.Equal(link, File.ReadAllText(file));
            Assert.Equal(time, File.GetLastWriteTimeUtc(file));
            Assert.Single(directory.GetFiles());

            Assert.True(SmbLinks.Write(file, SmbLinks.Create(Key, "share", "b.mkv", 8097)));
            Assert.NotEqual(time, File.GetLastWriteTimeUtc(file));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void GetStaleFiles_KeepsFilesBelowUnreadableDirectories()
    {
        var root = System.IO.Path.GetFullPath("library");
        string InRoot(params string[] parts) => System.IO.Path.Combine([root, .. parts]);

        var current = InRoot("Movies", "current.strm");
        var removed = InRoot("Movies", "removed.strm");
        var unreadable = InRoot("Shows", "Season 1", "episode.strm");
        var similarName = InRoot("Shows 2", "removed.strm");

        var stale = SmbLinks.GetStaleFiles(
            [current, removed, unreadable, similarName],
            new HashSet<string>(StringComparer.Ordinal) { current },
            [InRoot("Shows")]);

        Assert.Equal([removed, similarName], stale);
    }
}
