using System.Text;
using Android.Content;
using Environment = System.Environment;

namespace Jellyfin.Server.Android;

internal static class FontConfigInstaller
{
    private static readonly string[] FontDirectories =
    [
        "/system/fonts",
        "/product/fonts",
        "/system_ext/fonts"
    ];

    public static void EnsureInstalled(Context context)
    {
        var cacheDirectory = ServerPaths.FontCache(context);
        Directory.CreateDirectory(cacheDirectory);

        var configFile = ServerPaths.FontConfigFile(context);
        var content = BuildConfig(cacheDirectory);
        if (!File.Exists(configFile) || !string.Equals(File.ReadAllText(configFile), content, StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
            File.WriteAllText(configFile, content);
        }

        Environment.SetEnvironmentVariable("FONTCONFIG_FILE", configFile);
        Environment.SetEnvironmentVariable("FONTCONFIG_PATH", Path.GetDirectoryName(configFile));
    }

    private static string BuildConfig(string cacheDirectory)
    {
        var builder = new StringBuilder();
        builder.AppendLine("<?xml version=\"1.0\"?>");
        builder.AppendLine("<fontconfig>");
        foreach (var directory in FontDirectories)
        {
            if (Directory.Exists(directory))
            {
                builder.Append("  <dir>").Append(directory).AppendLine("</dir>");
            }
        }

        builder.Append("  <cachedir>").Append(cacheDirectory).AppendLine("</cachedir>");
        AppendAlias(builder, "sans-serif", "Roboto", "Noto Sans", "Noto Sans CJK JP");
        AppendAlias(builder, "serif", "Noto Serif", "Roboto Serif", "Noto Sans CJK JP");
        AppendAlias(builder, "monospace", "Droid Sans Mono", "Roboto Mono", "Noto Sans Mono CJK JP");
        AppendAlias(builder, "Arial", "sans-serif");
        AppendAlias(builder, "Helvetica", "sans-serif");
        AppendAlias(builder, "Times New Roman", "serif");
        AppendAlias(builder, "Courier New", "monospace");
        builder.AppendLine("</fontconfig>");
        return builder.ToString();
    }

    private static void AppendAlias(StringBuilder builder, string family, params string[] prefer)
    {
        builder.Append("  <alias><family>").Append(family).AppendLine("</family><prefer>");
        foreach (var preferredFamily in prefer)
        {
            builder.Append("    <family>").Append(preferredFamily).AppendLine("</family>");
        }

        builder.AppendLine("  </prefer></alias>");
    }
}
