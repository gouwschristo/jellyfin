using System.Security.Cryptography;
using System.Text.Json;
using Android.Content;

namespace Jellyfin.Server.Android;

internal sealed class SmbShare
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string Share { get; set; } = string.Empty;
    public string Domain { get; set; } = "WORKGROUP";
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public List<string> ExcludedFolders { get; set; } = [];

    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? $"{Host}/{Share}"
        : $"{Name} ({Host}/{Share})";
}

internal sealed class SmbConfiguration
{
    public string SigningKey { get; set; } = string.Empty;
    public int GatewayPort { get; set; } = 8097;
    public List<SmbShare> Shares { get; set; } = [];
}

internal static class SmbConfigStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    public static SmbConfiguration Load(Context context)
    {
        var path = ServerPaths.SmbSharesFile(context);
        SmbConfiguration config;
        if (File.Exists(path))
        {
            try
            {
                config = JsonSerializer.Deserialize<SmbConfiguration>(File.ReadAllText(path), SerializerOptions)
                    ?? new SmbConfiguration();
            }
            catch (JsonException)
            {
                config = new SmbConfiguration();
            }
        }
        else
        {
            config = new SmbConfiguration();
        }

        if (string.IsNullOrWhiteSpace(config.SigningKey))
        {
            config.SigningKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            Save(context, config);
        }

        config.Shares ??= [];
        return config;
    }

    public static void Save(Context context, SmbConfiguration config)
    {
        ServerPaths.EnsureDirectories(context);
        var path = ServerPaths.SmbSharesFile(context);
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(config, SerializerOptions));
        File.Move(tempPath, path, true);
    }
}
