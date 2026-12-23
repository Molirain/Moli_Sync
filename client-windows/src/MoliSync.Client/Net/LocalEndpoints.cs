using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MoliSync.Client.Sync;

namespace MoliSync.Client.Net;

/// <summary>
/// Reports the machine's private IPv4 addresses so other devices can attempt a
/// direct connection. Only routable LAN/VPN ranges are advertised; host-only
/// container/hypervisor switches are excluded so they do not crowd out real
/// LAN interfaces or slow down Happy Eyeballs probing.
/// </summary>
public static class LocalEndpoints
{
    public static IReadOnlyList<EndpointModel> Candidates(int port)
    {
        if (port is < 1 or > 65535)
        {
            return Array.Empty<EndpointModel>();
        }

        var results = new List<(EndpointModel Endpoint, bool HasGateway)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up ||
                networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            var name = networkInterface.Name.ToLowerInvariant();
            var description = networkInterface.Description.ToLowerInvariant();
            if (IsVirtualHostSwitch(name, description))
            {
                continue;
            }

            var interfaceIsVpn = IsVpnInterface(networkInterface.NetworkInterfaceType, name, description);

            IPInterfaceProperties properties;
            try
            {
                properties = networkInterface.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            var hasGateway = properties.GatewayAddresses.Any(
                gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                           !IPAddress.Any.Equals(gateway.Address));

            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(unicast.Address))
                {
                    continue;
                }
                if (!IsPrivate(unicast.Address))
                {
                    continue;
                }

                var isVpn = interfaceIsVpn || IsCarrierGradeNat(unicast.Address);
                var network = isVpn ? EndpointNetworks.Vpn : EndpointNetworks.Lan;
                var priority = isVpn ? 50 : 100;

                var ip = unicast.Address.ToString();
                if (!seen.Add(ip))
                {
                    continue;
                }
                results.Add((
                    new EndpointModel
                    {
                        Network = network,
                        Ip = ip,
                        Port = port,
                        Priority = priority,
                    },
                    hasGateway));
            }
        }

        return results
            .OrderByDescending(entry => entry.Endpoint.Priority)
            .ThenByDescending(entry => entry.HasGateway)
            .ThenBy(entry => entry.Endpoint.Ip, StringComparer.Ordinal)
            .Take(8)
            .Select(entry => entry.Endpoint)
            .ToArray();
    }

    internal static bool IsVpnInterface(NetworkInterfaceType type, string lowerName, string lowerDescription) =>
        type is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp ||
        lowerName.Contains("vpn", StringComparison.Ordinal) ||
        lowerName.Contains("tun", StringComparison.Ordinal) ||
        lowerName.Contains("tap", StringComparison.Ordinal) ||
        lowerName.Contains("wireguard", StringComparison.Ordinal) ||
        lowerName.Contains("tailscale", StringComparison.Ordinal) ||
        lowerName.Contains("zerotier", StringComparison.Ordinal) ||
        lowerName.StartsWith("wg", StringComparison.Ordinal) ||
        lowerDescription.Contains("vpn", StringComparison.Ordinal) ||
        lowerDescription.Contains("tunnel", StringComparison.Ordinal) ||
        lowerDescription.Contains("wireguard", StringComparison.Ordinal) ||
        lowerDescription.Contains("wintun", StringComparison.Ordinal) ||
        lowerDescription.Contains("tailscale", StringComparison.Ordinal) ||
        lowerDescription.Contains("zerotier", StringComparison.Ordinal);

    internal static bool IsVirtualHostSwitch(string lowerName, string lowerDescription) =>
        lowerName.Contains("vethernet (wsl", StringComparison.Ordinal) ||
        lowerName.Contains("vethernet (default switch", StringComparison.Ordinal) ||
        lowerName.Contains("docker", StringComparison.Ordinal) ||
        lowerName.Contains("vmnet", StringComparison.Ordinal) ||
        lowerName.Contains("virtualbox", StringComparison.Ordinal) ||
        lowerDescription.Contains("hyper-v virtual ethernet", StringComparison.Ordinal) ||
        lowerDescription.Contains("vmware virtual ethernet", StringComparison.Ordinal) ||
        lowerDescription.Contains("virtualbox host-only", StringComparison.Ordinal);

    internal static bool IsCarrierGradeNat(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
    }

    internal static bool IsPrivate(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] switch
        {
            10 => true,
            172 => bytes[1] >= 16 && bytes[1] <= 31,
            192 => bytes[1] == 168,
            100 => bytes[1] >= 64 && bytes[1] <= 127,
            _ => false,
        };
    }
}
