using Android.Content;
using Android.Util;
using SMBLibrary;

namespace Jellyfin.Server.Android;

internal static class SmbLibrarySynchronizer
{
    private const string Tag = "JellyfinServer";

    public static async Task SyncAllAsync(Context context, int gatewayPort, CancellationToken cancellationToken)
    {
        var configuration = SmbConfigStore.Load(context);
        var libraryRoot = ServerPaths.SmbLibrary(context);
        Directory.CreateDirectory(libraryRoot);

        foreach (var share in configuration.Shares)
        {
            SmbStatus.Set(share.Id, new SmbShareStatus(SmbSyncState.Waiting));
        }

        // Removed at the first change, so that a sync that gets interrupted still leads to a scan later.
        var scannedMarker = ServerPaths.SmbScannedMarker(context);
        var hasChanged = false;
        Action onChange = () =>
        {
            if (!hasChanged)
            {
                hasChanged = true;
                File.Delete(scannedMarker);
            }
        };

        var baseUrl = NetworkHelper.GetPrimaryUrl(gatewayPort);
        foreach (var share in configuration.Shares)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SmbStatus.Set(share.Id, new SmbShareStatus(SmbSyncState.Syncing));
            try
            {
                await Task.Run(
                    () => SyncShare(share, configuration.SigningKey, baseUrl, libraryRoot, onChange, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                SmbStatus.Set(share.Id, new SmbShareStatus(SmbSyncState.Failed, Error: ex.Message, FinishedAt: DateTime.Now));
                Log.Warn(Tag, $"SMB sync failed for '{share.DisplayName}': {ex.Message}");
            }
        }

        RemoveOrphanedShareDirectories(libraryRoot, configuration, onChange);
        if (hasChanged || configuration.Shares.Count > 0)
        {
            QueueLibraryScanIfNeeded(scannedMarker);
        }
    }

    private static void SyncShare(
        SmbShare share,
        string signingKey,
        string baseUrl,
        string libraryRoot,
        Action onChange,
        CancellationToken cancellationToken)
    {
        using var connection = SmbConnection.Connect(share);
        var shareDirectory = Path.Combine(libraryRoot, share.Id);
        Directory.CreateDirectory(shareDirectory);

        var generatedFiles = new HashSet<string>(StringComparer.Ordinal);
        var unreadableDirectories = new List<string>();
        SyncDirectory(
            connection,
            share,
            signingKey,
            baseUrl,
            string.Empty,
            shareDirectory,
            generatedFiles,
            unreadableDirectories,
            onChange,
            cancellationToken);

        var existingFiles = Directory.GetFiles(shareDirectory, "*.strm", SearchOption.AllDirectories).Select(Path.GetFullPath);
        foreach (var staleFile in SmbLinks.GetStaleFiles(existingFiles, generatedFiles, unreadableDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            onChange();
            File.Delete(staleFile);
        }

        DeleteEmptyDirectories(shareDirectory);
        SmbStatus.Set(share.Id, new SmbShareStatus(SmbSyncState.Synced, generatedFiles.Count, unreadableDirectories.Count, FinishedAt: DateTime.Now));
        Log.Info(Tag, $"SMB share '{share.DisplayName}' synchronized: {generatedFiles.Count} media files.");
    }

    private static void SyncDirectory(
        SmbConnection connection,
        SmbShare share,
        string signingKey,
        string baseUrl,
        string smbRelativeDirectory,
        string localDirectory,
        HashSet<string> generatedFiles,
        List<string> unreadableDirectories,
        Action onChange,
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
                // What was synchronized from the folder before is removed as stale.
                if (SmbLinks.IsExcluded(childRelativePath, share.Share, share.ExcludedFolders))
                {
                    continue;
                }

                var childLocalDirectory = Path.Combine(localDirectory, name);
                Directory.CreateDirectory(childLocalDirectory);
                try
                {
                    SyncDirectory(
                        connection,
                        share,
                        signingKey,
                        baseUrl,
                        childRelativePath,
                        childLocalDirectory,
                        generatedFiles,
                        unreadableDirectories,
                        onChange,
                        cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    unreadableDirectories.Add(Path.GetFullPath(childLocalDirectory));
                    Log.Warn(Tag, $"SMB directory '{share.DisplayName}/{childRelativePath}' skipped: {ex.Message}");
                }

                continue;
            }

            if (!SmbLinks.IsMediaFile(name))
            {
                continue;
            }

            var strmName = BuildStrmFileName(name, usedStrmNames);
            var localPath = Path.GetFullPath(Path.Combine(localDirectory, strmName));
            if (!localPath.StartsWith(Path.GetFullPath(localDirectory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            var signature = SmbLinks.Sign(signingKey, share.Id, childRelativePath);
            var url = $"{baseUrl}/smb/{signature}/{share.Id}?path={Uri.EscapeDataString(childRelativePath)}";
            Directory.CreateDirectory(localDirectory);
            if (!File.Exists(localPath) || !string.Equals(File.ReadAllText(localPath), url, StringComparison.Ordinal))
            {
                onChange();
                File.WriteAllText(localPath, url);
            }

            generatedFiles.Add(localPath);
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            SmbStatus.Set(share.Id, new SmbShareStatus(SmbSyncState.Syncing, generatedFiles.Count));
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

    private static void RemoveOrphanedShareDirectories(string libraryRoot, SmbConfiguration configuration, Action onChange)
    {
        var validDirectories = configuration.Shares.Select(share => share.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var directory in Directory.EnumerateDirectories(libraryRoot))
        {
            if (!validDirectories.Contains(Path.GetFileName(directory)))
            {
                try
                {
                    onChange();
                    Directory.Delete(directory, recursive: true);
                }
                catch (Exception ex)
                {
                    Log.Warn(Tag, $"Unable to remove stale SMB library folder '{directory}': {ex.Message}");
                }
            }
        }
    }

    private static void QueueLibraryScanIfNeeded(string scannedMarker)
    {
        if (File.Exists(scannedMarker))
        {
            return;
        }

        if (global::Jellyfin.Server.Program.QueueLibraryScan())
        {
            File.WriteAllText(scannedMarker, string.Empty);
            Log.Info(Tag, "Queued a library scan because the network shares have changed.");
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
