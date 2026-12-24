using System.Net;
using System.Net.Sockets;

namespace MailMonitor.Infrastructure.Pictures;

/// <summary>
/// Tells addresses on the internet from those of this computer, the local network and special ranges. A message must not be
/// able to make the application contact a router, printer or company server.
/// </summary>
internal static class PublicAddress
{
    private static readonly IPNetwork[] Blocked =
    [
        .. new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.0.0.0/24",
            "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16", "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3",
            // Inside 2000::/3: protocol assignments with Teredo, documentation, and 6to4, which carries an IPv4 address.
            "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20",
        }.Select(n => IPNetwork.Parse(n)),
    ];

    private static readonly IPNetwork GlobalUnicast = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");

    public static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (Nat64.Contains(address))
            {
                // Networks with IPv6 only reach IPv4 servers this way.
                address = new IPAddress(address.GetAddressBytes().AsSpan(12));
            }
            else if (!GlobalUnicast.Contains(address))
            {
                return false;
            }
        }

        return !Blocked.Any(n => n.Contains(address));
    }
}
