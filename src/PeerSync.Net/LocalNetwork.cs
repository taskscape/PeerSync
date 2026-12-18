using System.Net;
using System.Net.NetworkInformation;

namespace PeerSync.Net;

internal static class LocalNetwork
{
    // Classify the actual authenticated direct socket, independent of how its
    // endpoint was discovered. Relays never qualify for the LAN exemption.
    internal static bool Contains(IPAddress remote)
    {
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (IPAddress.IsLoopback(remote)) return true;
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp) continue;
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily != remote.AddressFamily || address.PrefixLength == 0) continue;
                    if (remote.IsIPv6LinkLocal && remote.ScopeId != address.Address.ScopeId) continue;
                    if (SharesPrefix(address.Address, remote, address.PrefixLength)) return true;
                }
            }
        }
        catch (Exception error) when (error is NetworkInformationException or PlatformNotSupportedException or ArgumentException)
        {
            // An unclassified route retains the bandwidth limit.
        }
        return false;
    }

    internal static bool SharesPrefix(IPAddress local, IPAddress remote, int bits)
    {
        byte[] left = local.GetAddressBytes(), right = remote.GetAddressBytes();
        if (bits <= 0 || bits > left.Length * 8 || left.Length != right.Length) return false;
        int full = bits / 8, tail = bits % 8;
        return left.AsSpan(0, full).SequenceEqual(right.AsSpan(0, full))
            && (tail == 0 || (left[full] ^ right[full]) >> (8 - tail) == 0);
    }
}
