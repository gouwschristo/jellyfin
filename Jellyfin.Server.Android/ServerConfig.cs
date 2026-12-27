using System.Xml;
using System.Xml.Serialization;
using Android.Content;
using MediaBrowser.Common.Net;

namespace Jellyfin.Server.Android;

internal static class ServerConfig
{
    private static readonly XmlSerializer Serializer = new(typeof(NetworkConfiguration));

    public static int ReadPort(Context context)
    {
        var path = ServerPaths.NetworkConfigFile(context);
        if (!File.Exists(path))
        {
            return ServerPaths.DefaultPort;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = XmlReader.Create(stream, CreateReaderSettings());
            var config = Serializer.Deserialize(reader) as NetworkConfiguration;
            return config?.InternalHttpPort is > 0 and <= 65535 ? config.InternalHttpPort : ServerPaths.DefaultPort;
        }
        catch
        {
            return ServerPaths.DefaultPort;
        }
    }

    public static void WritePort(Context context, int port)
    {
        if (port is < 1024 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1024 and 65535.");
        }

        ServerPaths.EnsureDirectories(context);
        var path = ServerPaths.NetworkConfigFile(context);
        NetworkConfiguration config;
        if (File.Exists(path))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = XmlReader.Create(stream, CreateReaderSettings());
                config = Serializer.Deserialize(reader) as NetworkConfiguration ?? new NetworkConfiguration();
            }
            catch
            {
                config = new NetworkConfiguration();
            }
        }
        else
        {
            config = new NetworkConfiguration();
        }

        config.InternalHttpPort = port;
        config.PublicHttpPort = port;

        var tempPath = path + ".tmp";
        using (var stream = File.Create(tempPath))
        {
            Serializer.Serialize(stream, config);
        }

        File.Move(tempPath, path, true);
    }

    private static XmlReaderSettings CreateReaderSettings()
        => new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        };
}
