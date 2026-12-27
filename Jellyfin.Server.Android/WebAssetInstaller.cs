using System.Globalization;
using System.IO.Compression;
using Android.Content;

namespace Jellyfin.Server.Android;

internal static class WebAssetInstaller
{
    private const string MarkerFileName = ".jellyfin-asset-version";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task EnsureInstalledAsync(Context context, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ServerPaths.EnsureDirectories(context);

            var packageInfo = context.PackageManager?.GetPackageInfo(context.PackageName!, 0);
            var version = (packageInfo?.LastUpdateTime ?? 0).ToString(CultureInfo.InvariantCulture);

            await ExtractIfNeededAsync(
                context,
                "jellyfin-web.zip",
                ServerPaths.Web(context),
                version,
                cancellationToken).ConfigureAwait(false);

            await ExtractIfNeededAsync(
                context,
                "server-wwwroot.zip",
                Path.Combine(ServerPaths.ContentRoot(context), "wwwroot"),
                version,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task ExtractIfNeededAsync(
        Context context,
        string assetName,
        string destinationDirectory,
        string version,
        CancellationToken cancellationToken)
    {
        var markerPath = Path.Combine(destinationDirectory, MarkerFileName);
        if (File.Exists(markerPath))
        {
            var installedVersion = await File.ReadAllTextAsync(markerPath, cancellationToken).ConfigureAwait(false);
            if (string.Equals(installedVersion, version, StringComparison.Ordinal))
            {
                return;
            }
        }

        var cacheDirectory = ServerPaths.Cache(context);
        Directory.CreateDirectory(cacheDirectory);
        var zipPath = Path.Combine(cacheDirectory, assetName + ".download");
        var extractDirectory = destinationDirectory + ".extract";

        try
        {
            using (var source = context.Assets!.Open(assetName))
            using (var destination = File.Create(zipPath))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            }

            DeleteDirectory(extractDirectory);
            await ZipFile.ExtractToDirectoryAsync(zipPath, extractDirectory, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(extractDirectory, MarkerFileName), version, cancellationToken).ConfigureAwait(false);

            DeleteDirectory(destinationDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationDirectory)!);
            Directory.Move(extractDirectory, destinationDirectory);
        }
        finally
        {
            TryDeleteFile(zipPath);
            DeleteDirectory(extractDirectory);
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of a temporary download.
        }
    }
}
