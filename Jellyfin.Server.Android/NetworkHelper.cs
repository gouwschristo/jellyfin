using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Jellyfin.Server.Android;

internal static class NetworkHelper
{
    public static IReadOnlyList<string> GetLanAddresses()
    {
        var addresses = new List<(int Priority, string Address)>();
        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus != OperationalStatus.Up
                    || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                var priority = networkInterface.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Wireless80211 => 0,
                    NetworkInterfaceType.Ethernet => 1,
                    _ => 2
                };

                foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address))
                    {
                        continue;
                    }

                    var bytes = unicast.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                    {
                        continue;
                    }

                    addresses.Add((priority, unicast.Address.ToString()));
                }
            }
        }
        catch
        {
            // Interface enumeration can fail while networking is changing.
        }

        return addresses
            .DistinctBy(static x => x.Address)
            .OrderBy(static x => x.Priority)
            .ThenBy(static x => x.Address, StringComparer.Ordinal)
            .Select(static x => x.Address)
            .ToList();
    }

    public static string GetPrimaryUrl(int port)
    {
        var addresses = GetLanAddresses();
        return addresses.Count == 0 ? $"http://127.0.0.1:{port}" : $"http://{addresses[0]}:{port}";
    }
}
