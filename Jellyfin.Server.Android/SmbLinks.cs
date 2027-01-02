using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Server.Android;

/// <summary>
/// Platform-independent rules for the links between .strm files and the SMB gateway.
/// </summary>
internal static partial class SmbLinks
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
    /// Creates the link that is stored in a .strm file. It uses the loopback address, so that it stays the same when
    /// the address of the device changes. Clients get the current address through <see cref="WithBaseUrl"/>.
    /// </summary>
    public static string Create(string signingKey, string shareId, string relativePath, int gatewayPort)
        => $"http://127.0.0.1:{gatewayPort}/smb/{Sign(signingKey, shareId, relativePath)}/{shareId}?path={Uri.EscapeDataString(relativePath)}";

    /// <summary>
    /// Replaces the host and port of a gateway link. Any other URL is returned unchanged.
    /// </summary>
    public static string WithBaseUrl(string url, string baseUrl)
    {
        var match = GatewayLinkRegex().Match(url);
        return match.Success ? baseUrl + match.Groups[1].Value : url;
    }

    /// <summary>
    /// Writes a link if it differs from what the file contains.
    /// </summary>
    /// <returns><c>true</c> if the file now refers to different media, <c>false</c> if at most the address has changed.</returns>
    public static bool Write(string file, string url)
    {
        var current = File.Exists(file) ? File.ReadAllText(file) : null;
        if (string.Equals(current, url, StringComparison.Ordinal))
        {
            return false;
        }

        var isSameMedia = current is not null && string.Equals(WithBaseUrl(current, string.Empty), WithBaseUrl(url, string.Empty), StringComparison.Ordinal);
        if (!isSameMedia)
        {
            File.WriteAllText(file, url);
            return true;
        }

        // Jellyfin looks up the metadata again when the modification time changes, so it is kept.
        var temporaryFile = file + ".tmp";
        File.WriteAllText(temporaryFile, url);
        File.SetLastWriteTimeUtc(temporaryFile, File.GetLastWriteTimeUtc(file));
        File.Move(temporaryFile, file, overwrite: true);
        return false;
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

    [GeneratedRegex("^http://[^/]+(/smb/[0-9a-f]{64}/.+)$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex GatewayLinkRegex();

    private static byte[] ComputeSignature(string signingKey, string shareId, string relativePath)
        => HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes(shareId + "\n" + relativePath));
}
