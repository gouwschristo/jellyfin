using System.Collections.Concurrent;

namespace Jellyfin.Server.Android;

internal enum SmbSyncState
{
    Waiting,
    Syncing,
    Synced,
    Failed
}

internal sealed record SmbShareStatus(SmbSyncState State, int FileCount = 0, int SkippedFolders = 0, string? Error = null, DateTime? FinishedAt = null);

/// <summary>
/// The latest synchronization result of each share, for display in the app.
/// </summary>
internal static class SmbStatus
{
    private static readonly ConcurrentDictionary<string, SmbShareStatus> Statuses = new(StringComparer.Ordinal);

    public static SmbShareStatus? Get(string shareId)
        => Statuses.TryGetValue(shareId, out var status) ? status : null;

    public static void Set(string shareId, SmbShareStatus status)
        => Statuses[shareId] = status;

    public static void Clear()
        => Statuses.Clear();
}
