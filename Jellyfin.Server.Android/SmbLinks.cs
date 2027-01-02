using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Server.Android;

/// <summary>
/// Platform-independent rules for the links between .strm files and the SMB gateway.
/// </summary>
internal static class SmbLinks
{
    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".flv", ".mpg", ".mpeg",
        ".m2ts", ".ts", ".vob", ".iso", ".ogv", ".3gp",
        ".mp3", ".flac", ".aac", ".m4a", ".ogg", ".oga", ".opus", ".wav", ".wma", ".ape", ".alac"
    };

    public static bool IsMediaFile(string path)
        => MediaExtensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// Signs a single file, so that a link to it cannot be altered to read another file on the share.
    /// </summary>
    public static string Sign(string signingKey, string shareId, string relativePath)
        => Convert.ToHexStringLower(ComputeSignature(signingKey, shareId, relativePath));

    public static bool IsValidSignature(string signature, string signingKey, string shareId, string relativePath)
    {
        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(signingKey))
        {
            return false;
        }

        var expected = Sign(signingKey, shareId, relativePath);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(signature), Encoding.UTF8.GetBytes(expected));
    }

    /// <summary>
    /// Gets the files that no longer exist on the share. Files below a directory that could not be read are
    /// kept, because nothing is known about them.
    /// </summary>
    public static IEnumerable<string> GetStaleFiles(
        IEnumerable<string> existingFiles,
        IReadOnlySet<string> generatedFiles,
        IReadOnlyCollection<string> unreadableDirectories)
        => existingFiles.Where(file => !generatedFiles.Contains(file)
            && !unreadableDirectories.Any(directory => file.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.Ordinal)));

    /// <summary>
    /// Splits a comma-separated list of folders, in any slash style.
    /// </summary>
    public static List<string> ParseFolders(string text)
        => text.Split(',')
            .Select(folder => folder.Trim().Replace('\\', '/').Trim('/'))
            .Where(folder => folder.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Checks whether a folder should be skipped. Folders are relative to the share, but may also start with its name.
    /// </summary>
    public static bool IsExcluded(string relativePath, string shareName, IEnumerable<string> excludedFolders)
        => excludedFolders.Any(folder => string.Equals(folder, relativePath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(folder, shareName + "/" + relativePath, StringComparison.OrdinalIgnoreCase));

    private static byte[] ComputeSignature(string signingKey, string shareId, string relativePath)
        => HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes(shareId + "\n" + relativePath));
}
