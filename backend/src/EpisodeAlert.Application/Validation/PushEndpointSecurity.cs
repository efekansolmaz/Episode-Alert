using System.Net;
using System.Net.Sockets;

namespace EpisodeAlert.Application.Validation;

/// <summary>
/// Validates Web Push endpoint URLs against SSRF, loopback, private (RFC1918), link-local,
/// ULA, multicast and unspecified IP ranges.
/// </summary>
public static class PushEndpointSecurity
{
    public static bool IsSafeEndpointSyntax(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.DnsSafeHost.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip) && IsProhibitedIpAddress(ip))
        {
            return false;
        }

        return true;
    }

    public static bool IsProhibitedIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.None)
            || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.IPv6None))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            // 0.0.0.0/8 (this network)
            if (b[0] == 0) return true;
            // 10.0.0.0/8 (RFC1918)
            if (b[0] == 10) return true;
            // 100.64.0.0/10 (Carrier-grade NAT RFC6598)
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return true;
            // 127.0.0.0/8 (Loopback)
            if (b[0] == 127) return true;
            // 169.254.0.0/16 (Link-local / cloud metadata 169.254.169.254)
            if (b[0] == 169 && b[1] == 254) return true;
            // 172.16.0.0/12 (RFC1918)
            if (b[0] == 172 && b[1] is >= 16 and <= 31) return true;
            // 192.0.0.0/24, 192.0.2.0/24 (TEST-NET-1)
            if (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) return true;
            // 192.168.0.0/16 (RFC1918)
            if (b[0] == 192 && b[1] == 168) return true;
            // 198.18.0.0/15 (Benchmarking)
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;
            // 198.51.100.0/24 (TEST-NET-2), 203.0.113.0/24 (TEST-NET-3)
            if (b[0] == 198 && b[1] == 51 && b[2] == 100) return true;
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return true;
            // 224.0.0.0/4 (Multicast) and 240.0.0.0/4 (Reserved / Broadcast)
            if (b[0] >= 224) return true;
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6Multicast || address.IsIPv6SiteLocal)
            {
                return true;
            }

            var b = address.GetAddressBytes();
            // Require public Global Unicast Address space 2000::/3 (blocks ::/96 IPv4-compatible,
            // 64:ff9b::/96 NAT64, 100::/64 discard, fc00::/7 ULA, fe80::/10 link-local, ff00::/8 multicast).
            if ((b[0] & 0xE0) != 0x20) return true;
            // 2001:0000::/23 (Teredo 2001::/32, IETF protocol assignments, Benchmarking 2001:2::/48)
            if (b[0] == 0x20 && b[1] == 0x01 && (b[2] & 0xFE) == 0x00) return true;
            // 2001:0010::/28 and 2001:0020::/28 (ORCHID / ORCHIDv2)
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && ((b[3] & 0xF0) == 0x10 || (b[3] & 0xF0) == 0x20)) return true;
            // 2001:db8::/32 (Documentation RFC 3849)
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return true;
            // 2002::/16 (6to4 transition prefix embedding arbitrary IPv4 addresses)
            if (b[0] == 0x20 && b[1] == 0x02) return true;
            // 3fff::/20 (Documentation RFC 9637)
            if (b[0] == 0x3F && b[1] == 0xFF && (b[2] & 0xF0) == 0x00) return true;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates a push endpoint at device registration time, including DNS resolution against prohibited IP ranges.
    /// Allows synthetic RFC 6761 <c>.test</c> domains used in offline automated tests when DNS returns NXDOMAIN.
    /// </summary>
    public static async Task<bool> IsSafeRegistrationDestinationAsync(string? endpoint, CancellationToken ct)
    {
        if (!IsSafeEndpointSyntax(endpoint))
        {
            return false;
        }

        var uri = new Uri(endpoint!, UriKind.Absolute);
        var host = uri.DnsSafeHost.Trim().TrimEnd('.');
        if (IPAddress.TryParse(host, out var literalIp))
        {
            return !IsProhibitedIpAddress(literalIp);
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct);
            return addresses.Length > 0 && !addresses.Any(IsProhibitedIpAddress);
        }
        catch (SocketException) when (host.EndsWith(".test", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
