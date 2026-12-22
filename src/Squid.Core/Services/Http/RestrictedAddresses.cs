using System.Net;
using System.Net.Sockets;

namespace Squid.Core.Services.Http;

/// <summary>
/// Addresses a request to a host a user named must not reach: unspecified, link-local, multicast and cloud metadata. Loopback is asked separately, since some
/// callers let the operator allow it. Private ranges are not restricted: self-hosted servers usually live on the intranet.
/// </summary>
public static class RestrictedAddresses
{
    private static readonly IPAddress[] MetadataAddresses =
    [
        IPAddress.Parse("169.254.169.254"),
        IPAddress.Parse("100.100.100.200"),
        IPAddress.Parse("168.63.129.16"),
        IPAddress.Parse("fd00:ec2::254"),
        IPAddress.Parse("fd00:ec2::23")
    ];

    private static readonly byte[] Nat64Prefix = [0, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0];

    public static bool IsLoopback(IPAddress address) => IPAddress.IsLoopback(Unmapped(address));

    public static bool IsRestricted(IPAddress address)
    {
        var candidate = Unmapped(address);

        return IsUnspecified(candidate) || IsLinkLocal(candidate) || IsMulticastOrBroadcast(candidate) || MetadataAddresses.Contains(candidate);
    }

    // An IPv4 address can be written inside an IPv6 one: mapped (::ffff:a.b.c.d), compatible (::a.b.c.d) or through NAT64 (64:ff9b::a.b.c.d).
    private static IPAddress Unmapped(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback)) return address;
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();

        var bytes = address.GetAddressBytes();
        var isEmbedded = bytes.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0 || bytes.AsSpan(0, 12).SequenceEqual(Nat64Prefix);

        return isEmbedded ? new IPAddress(bytes.AsSpan(12)) : address;
    }

    private static bool IsUnspecified(IPAddress address) => address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None) || address.Equals(IPAddress.IPv6None);

    private static bool IsLinkLocal(IPAddress address)
        => address.AddressFamily == AddressFamily.InterNetworkV6 ? address.IsIPv6LinkLocal : address.GetAddressBytes() is [169, 254, _, _];

    private static bool IsMulticastOrBroadcast(IPAddress address)
        => address.AddressFamily == AddressFamily.InterNetworkV6 ? address.IsIPv6Multicast : address.GetAddressBytes()[0] >= 224;
}
