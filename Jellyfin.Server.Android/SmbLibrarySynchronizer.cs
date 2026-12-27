using Android.Content;
using Android.Util;
using SMBLibrary;

namespace Jellyfin.Server.Android;

internal static class SmbLibrarySynchronizer
{
    private const string Tag = "JellyfinServer";

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".flv", ".mpg", ".mpeg",
        ".m2ts", ".ts", ".vob", ".iso", ".ogv", ".3gp",
        ".mp3", ".flac", ".aac", ".m4a", ".ogg", ".oga", ".opus", ".wav", ".wma", ".ape", ".alac",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".tiff", ".tif"
    };

    public static async Task SyncAllAsync(Context context, int gatewayPort, CancellationToken cancellationToken)
    {
        var configuration = SmbConfigStore.Load(context);
        var libraryRoot = ServerPaths.SmbLibrary(context);
        Directory.CreateDirectory(libraryRoot);

        var baseUrl = NetworkHelper.GetPrimaryUrl(gatewayPort);
        foreach (var share in configuration.Shares)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await Task.Run(
                    () => SyncShare(context, share, configuration.Token, baseUrl, libraryRoot, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Warn(Tag, $"SMB sync failed for '{share.DisplayName}': {ex.Message}");
            }
        }

        RemoveOrphanedShareDirectories(libraryRoot, configuration);
    }

    private static void SyncShare(
        Context context,
        SmbShare share,
        string token,
        string baseUrl,
        string libraryRoot,
        CancellationToken cancellationToken)
    {
        using var connection = SmbConnection.Connect(share);
        var shareDirectory = Path.Combine(libraryRoot, share.Id);
        Directory.CreateDirectory(shareDirectory);

        var generatedFiles = new HashSet<string>(StringComparer.Ordinal);
        SyncDirectory(
            connection,
            share,
            token,
            baseUrl,
            string.Empty,
            shareDirectory,
            generatedFiles,
            cancellationToken);

        foreach (var existingFile in Directory.EnumerateFiles(shareDirectory, "*.strm", SearchOption.AllDirectories))
        {
            if (!generatedFiles.Contains(Path.GetFullPath(existingFile)))
            {
                File.Delete(existingFile);
            }
        }

        DeleteEmptyDirectories(shareDirectory);
        Log.Info(Tag, $"SMB share '{share.DisplayName}' synchronized: {generatedFiles.Count} media files.");
    }

    private static void SyncDirectory(
        SmbConnection connection,
        SmbShare share,
        string token,
        string baseUrl,
        string smbRelativeDirectory,
        string localDirectory,
        HashSet<string> generatedFiles,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directoryHandleOpen = connection.Store.CreateFile(
            out var handle,
            out _,
            SmbConnection.ToSmbPath(smbRelativeDirectory),
            AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE,
            SMBLibrary.FileAttributes.Directory,
            ShareAccess.Read | ShareAccess.Write,
            CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT,
            null);
        if (directoryHandleOpen != NTStatus.STATUS_SUCCESS || handle is null)
        {
            throw new IOException($"Unable to open SMB directory '{smbRelativeDirectory}' ({directoryHandleOpen}).");
        }

        List<QueryDirectoryFileInformation> entries;
        try
        {
            var status = connection.Store.QueryDirectory(
                out entries,
                handle,
                "*",
                FileInformationClass.FileIdBothDirectoryInformation);
            if (status is not (NTStatus.STATUS_SUCCESS or NTStatus.STATUS_NO_MORE_FILES))
            {
                throw new IOException($"Unable to list SMB directory '{smbRelativeDirectory}' ({status}).");
            }
        }
        finally
        {
            connection.Store.CloseFile(handle);
        }

        var usedStrmNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.OfType<FileIdBothDirectoryInformation>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = entry.FileName;
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || entry.FileAttributes.HasFlag(SMBLibrary.FileAttributes.ReparsePoint))
            {
                continue;
            }

            var childRelativePath = string.IsNullOrEmpty(smbRelativeDirectory)
                ? name
                : smbRelativeDirectory + "/" + name;

            if (entry.FileAttributes.HasFlag(SMBLibrary.FileAttributes.Directory))
            {
                var childLocalDirectory = Path.Combine(localDirectory, name);
                Directory.CreateDirectory(childLocalDirectory);
                try
                {
                    SyncDirectory(
                        connection,
                        share,
                        token,
                        baseUrl,
                        childRelativePath,
                        childLocalDirectory,
                        generatedFiles,
                        cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warn(Tag, $"SMB directory '{share.DisplayName}/{childRelativePath}' skipped: {ex.Message}");
                }

                continue;
            }

            if (!MediaExtensions.Contains(Path.GetExtension(name)))
            {
                continue;
            }

            var strmName = BuildStrmFileName(name, usedStrmNames);
            var localPath = Path.GetFullPath(Path.Combine(localDirectory, strmName));
            if (!localPath.StartsWith(Path.GetFullPath(localDirectory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            var url = $"{baseUrl}/smb/{token}/{share.Id}?path={Uri.EscapeDataString(childRelativePath)}";
            Directory.CreateDirectory(localDirectory);
            if (!File.Exists(localPath) || !string.Equals(File.ReadAllText(localPath), url, StringComparison.Ordinal))
            {
                File.WriteAllText(localPath, url);
            }

            generatedFiles.Add(localPath);
        }
    }

    private static string BuildStrmFileName(string mediaFileName, HashSet<string> usedNames)
    {
        var baseName = Path.GetFileNameWithoutExtension(mediaFileName);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "media";
        }

        var candidate = baseName + ".strm";
        if (usedNames.Add(candidate))
        {
            return candidate;
        }

        var extension = Path.GetExtension(mediaFileName).TrimStart('.');
        candidate = $"{baseName} ({extension}).strm";
        var index = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = $"{baseName} ({extension} {index++}).strm";
        }

        return candidate;
    }

    private static void RemoveOrphanedShareDirectories(string libraryRoot, SmbConfiguration configuration)
    {
        var validDirectories = configuration.Shares.Select(share => share.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(libraryRoot))
        {
            if (!validDirectories.Contains(Path.GetFileName(directory)))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex)
                {
                    Log.Warn(Tag, $"Unable to remove stale SMB library folder '{directory}': {ex.Message}");
                }
            }
        }
    }

    private static void DeleteEmptyDirectories(string root)
    {
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch (Exception)
            {
                // Best-effort cleanup.
            }
        }
    }
}
