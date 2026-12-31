using System.Net;
using System.Net.Sockets;

namespace MOSMOS.Tools.Web;

/// <summary>
/// URL and address checks for web page reading. Only public internet hosts are allowed; loopback, private,
/// link-local, carrier-grade NAT, multicast and reserved addresses are rejected before any request is sent.
/// </summary>
public static class WebUrlPolicy
{
    public const string BlockedAddressMessage = "Local and private network addresses are blocked for web page reading.";

    public static bool TryValidate(string? url, out Uri? uri, out string error)
    {
        uri = null;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed))
        {
            error = "Provide an absolute HTTP or HTTPS URL.";
            return false;
        }

        if (!TryValidate(parsed, out error))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    public static bool TryValidateEndpoint(string? url, out Uri? uri, out string error)
    {
        uri = null;
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed) || !IsHttpEndpoint(parsed))
        {
            error = "Provide an absolute HTTP or HTTPS endpoint URL.";
            return false;
        }

        uri = parsed;
        error = string.Empty;
        return true;
    }

    public static bool IsHttpEndpoint(Uri? uri) =>
        uri is not null &&
        uri.IsAbsoluteUri &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        uri.IdnHost.TrimEnd('.').Length > 0;

    public static bool TryValidate(Uri? uri, out string error)
    {
        if (uri is null || !uri.IsAbsoluteUri ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "Only absolute HTTP and HTTPS URLs can be opened.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "URLs with embedded credentials are not supported.";
            return false;
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (host.Length == 0)
        {
            error = "The URL has no host name.";
            return false;
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            error = BlockedAddressMessage;
            return false;
        }

        if (IPAddress.TryParse(host, out var literal) && !IsPublicAddress(literal))
        {
            error = BlockedAddressMessage;
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 0 || bytes[0] == 10 || bytes[0] == 127) return false;
            if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) return false;
            if (bytes[0] == 169 && bytes[1] == 254) return false;
            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return false;
            if (bytes[0] == 192 && bytes[1] == 168) return false;
            if (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) return false;
            if (bytes[0] == 198 && bytes[1] is 18 or 19) return false;
            if (bytes[0] >= 224) return false;
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback) ||
                address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast ||
                address.IsIPv6UniqueLocal)
            {
                return false;
            }

            var bytes = address.GetAddressBytes();
            if ((bytes[0] & 0xFE) == 0xFC) return false;
            // 6to4 (2002::/16) and Teredo (2001:0::/32) can embed private IPv4 addresses.
            if (bytes[0] == 0x20 && bytes[1] == 0x02) return false;
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00) return false;
            return true;
        }

        return false;
    }
}
