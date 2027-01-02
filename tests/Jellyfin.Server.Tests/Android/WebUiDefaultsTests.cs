using System;
using System.IO;
using Emby.Server.Implementations.Serialization;
using Jellyfin.Server.Android;
using MediaBrowser.Model.Branding;
using Xunit;

namespace Jellyfin.Server.Tests.Android;

public sealed class WebUiDefaultsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("jellyfin-branding-").FullName;
    private readonly MyXmlSerializer _serializer = new();

    private string BrandingFile => Path.Combine(_directory, "branding.xml");

    private string Marker => Path.Combine(_directory, "marker");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Apply_NoBranding_AddsCss()
    {
        Assert.True(WebUiDefaults.Apply(BrandingFile, Marker));
        Assert.Equal(WebUiDefaults.PlaybackCss, Read().CustomCss);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("body > a { color: red; }")]
    public void Apply_ExistingBranding_KeepsIt(string? css)
    {
        Write(new BrandingOptions { LoginDisclaimer = "Hi & welcome", CustomCss = css, SplashscreenEnabled = true });

        Assert.True(WebUiDefaults.Apply(BrandingFile, Marker));

        var options = Read();
        Assert.Equal("Hi & welcome", options.LoginDisclaimer);
        Assert.True(options.SplashscreenEnabled);
        Assert.StartsWith(css ?? string.Empty, options.CustomCss, StringComparison.Ordinal);
        Assert.EndsWith(WebUiDefaults.PlaybackCss, options.CustomCss, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_RemovedByUser_StaysRemoved()
    {
        WebUiDefaults.Apply(BrandingFile, Marker);
        Write(new BrandingOptions { CustomCss = string.Empty });

        Assert.False(WebUiDefaults.Apply(BrandingFile, Marker));
        Assert.Equal(string.Empty, Read().CustomCss);
    }

    [Fact]
    public void Apply_AlreadyAddedByUser_IsNotDuplicated()
    {
        Write(new BrandingOptions { CustomCss = WebUiDefaults.PlaybackCss });

        Assert.False(WebUiDefaults.Apply(BrandingFile, Marker));
        Assert.Equal(WebUiDefaults.PlaybackCss, Read().CustomCss);
    }

    private BrandingOptions Read() => (BrandingOptions)_serializer.DeserializeFromFile(typeof(BrandingOptions), BrandingFile)!;

    private void Write(BrandingOptions options) => _serializer.SerializeToFile(options, BrandingFile);
}
