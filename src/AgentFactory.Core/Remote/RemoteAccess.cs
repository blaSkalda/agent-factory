using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AgentFactory.Core.Remote;

/// <summary>
/// The pairing token: 32 random bytes, base64url. The phone gets it once through the QR code (in the URL's fragment,
/// which a browser never sends to a server) and sends it as <c>Authorization: Bearer</c> on every API call.
/// </summary>
public static class RemoteToken
{
    public static string New() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>Constant-time comparison (of hashes, so the length does not leak either).</summary>
    public static bool Matches(string expected, string? presented)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(presented)) return false;
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)),
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)));
    }

    /// <summary>The token from an <c>Authorization: Bearer …</c> header value, or null.</summary>
    public static string? FromHeader(string? header) =>
        header is { Length: > 7 } && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Where the server listens. Never on every interface: loopback (this PC), the Tailscale address (100.64.0.0/10, the
/// carrier-grade NAT range Tailscale assigns; traffic there is WireGuard-encrypted end to end) and, only when the user
/// allows it, the home network's private addresses (plain HTTP on the Wi-Fi, readable by anyone on that network).
/// </summary>
public static class RemoteNetwork
{
    public static bool IsTailnet(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 100 && (b[1] & 0xC0) == 64;
    }

    /// <summary>RFC 1918 private IPv4 (10/8, 172.16/12, 192.168/16): a home or office network.</summary>
    public static bool IsPrivateLan(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>The machine's IPv4 addresses on interfaces that are up.</summary>
    public static IReadOnlyList<IPAddress> LocalAddresses()
    {
        try
        {
            return
            [
                .. NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Select(a => a.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Distinct(),
            ];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    /// <summary>What to listen on: loopback, every Tailscale address, and the private LAN ones when allowed.</summary>
    public static IReadOnlyList<IPAddress> ListenAddresses(IEnumerable<IPAddress> local, bool allowLan) =>
        [IPAddress.Loopback, .. local.Where(a => IsTailnet(a) || (allowLan && IsPrivateLan(a))).Distinct()];
}
