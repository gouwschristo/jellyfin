using Android.Content;

namespace Jellyfin.Server.Android;

internal static class ServerPaths
{
    public const int DefaultPort = 8096;

    private static string RootDir(Context context)
        => Path.Combine(context.FilesDir!.AbsolutePath, "jellyfin");

    public static string ProgramData(Context context)
        => Path.Combine(RootDir(context), "data");

    public static string Config(Context context)
        => Path.Combine(RootDir(context), "config");

    public static string Log(Context context)
        => Path.Combine(RootDir(context), "log");

    public static string Cache(Context context)
        => Path.Combine(context.CacheDir!.AbsolutePath, "jellyfin");

    public static string Temp(Context context)
        => Path.Combine(Cache(context), "temp");

    public static string Web(Context context)
        => Path.Combine(RootDir(context), "web");

    public static string ContentRoot(Context context)
        => Path.Combine(RootDir(context), "content");

    public static string NetworkConfigFile(Context context)
        => Path.Combine(Config(context), "network.xml");

    public static string BrandingFile(Context context)
        => Path.Combine(Config(context), "branding.xml");

    public static string BrandingAppliedMarker(Context context)
        => Path.Combine(Config(context), "branding-defaults-applied");

    public static string SmbLibrary(Context context)
        => Path.Combine(ProgramData(context), "smb-library");

    public static string SmbSharesFile(Context context)
        => Path.Combine(Config(context), "smb-shares.json");

    /// <summary>
    /// Exists while the Jellyfin library reflects everything that was synchronized from the shares.
    /// </summary>
    public static string SmbScannedMarker(Context context)
        => Path.Combine(Config(context), "smb-library-scanned");

    public static string FontConfigFile(Context context)
        => Path.Combine(Config(context), "fonts.conf");

    public static string FontCache(Context context)
        => Path.Combine(Cache(context), "fontconfig");

    public static string NativeLibraryDir(Context context)
        => context.ApplicationInfo?.NativeLibraryDir ?? string.Empty;

    public static string FfmpegPath(Context context)
        => Path.Combine(NativeLibraryDir(context), "libffmpeg.so");

    public static void EnsureDirectories(Context context)
    {
        Directory.CreateDirectory(ProgramData(context));
        Directory.CreateDirectory(Config(context));
        Directory.CreateDirectory(Log(context));
        Directory.CreateDirectory(Cache(context));
        Directory.CreateDirectory(Temp(context));
        Directory.CreateDirectory(ContentRoot(context));
    }
}
