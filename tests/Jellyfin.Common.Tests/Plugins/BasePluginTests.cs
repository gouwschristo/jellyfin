using System;
using MediaBrowser.Common.Plugins;
using Xunit;

namespace Jellyfin.Common.Tests.Plugins;

public class BasePluginTests
{
    [Fact]
    public void CanUninstall_EmptyAssemblyPath_ReturnsFalse()
    {
        var plugin = new TestPlugin();
        plugin.SetAttributes(string.Empty, "data", new Version(1, 0));

        Assert.False(plugin.CanUninstall);
    }

    [Fact]
    public void GetPluginInfo_EmptyAssemblyPath_ReturnsInfo()
    {
        var plugin = new TestPlugin();
        plugin.SetAttributes(string.Empty, "data", new Version(1, 0));

        var info = plugin.GetPluginInfo();

        Assert.False(info.CanUninstall);
        Assert.Equal("Test", info.Name);
    }

    private sealed class TestPlugin : BasePlugin
    {
        public override string Name => "Test";
    }
}
