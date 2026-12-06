using System.Net;
using System.Net.Sockets;
using TalentReservoir.Application.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>A host the server owner allows although it is private: with a port, only that port; without, 993 and 143.</summary>
public sealed record ImapPrivateHost(string Host, int? Port);

/// <summary>
/// Server settings for IMAP sources (ADR 0022). <see cref="PrivateHosts"/> (TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS) are
/// hosts the server owner allows although they are private, loopback or internal: a mail server on the LAN, or Proton
/// Mail Bridge beside the stack (<c>protonmail-bridge:1143</c>). Entries are <c>host</c>, <c>host:port</c>,
/// <c>[ipv6]:port</c> or a bare IPv6 address. Everything else must be a public address on port 993 or 143.
/// </summary>
public sealed record ImapSettings(IReadOnlyList<ImapPrivateHost> PrivateHosts)
{
    public static readonly ImapSettings Default = new([]);

    public static ImapSettings Parse(string? value) => new(
        (value ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Entry).OfType<ImapPrivateHost>().Distinct().ToList());

    private static ImapPrivateHost? Entry(string entry)
    {
        entry = entry.ToLowerInvariant();
        if (entry.StartsWith('['))
        {
            var close = entry.IndexOf(']', StringComparison.Ordinal);
            if (close < 0) return null;
            var host = entry[1..close];
            var rest = entry[(close + 1)..];
            if (rest.Length == 0) return new(host, null);
            return rest.StartsWith(':') && PortOf(rest[1..]) is { } p ? new(host, p) : null;
        }
        var colons = entry.Count(c => c == ':');
        if (colons == 1)
        {
            var at = entry.IndexOf(':', StringComparison.Ordinal);
            return PortOf(entry[(at + 1)..]) is { } p ? new(entry[..at], p) : null;
        }
        return new(entry, null); // a name, an IPv4 address, or a bare IPv6 address
    }

    private static int? PortOf(string text) =>
        int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535 ? p : null;

    /// <summary>Whether this host may be private, on this port.</summary>
    public bool IsListed(string host, int port)
    {
        host = host.Trim().ToLowerInvariant();
        return PrivateHosts.Any(h => h.Host == host && (h.Port is { } p ? p == port : ImapEndpointGuard.PublicPorts.Contains(port)));
    }
}

/// <summary>
/// Where the Worker may open an IMAP connection (ADR 0022). An admin types the host, so it could name an internal
/// service (the database beside the Worker, a cloud metadata address): the host is resolved once, every address it
/// resolves to must be public unless the host is listed by the server owner, and the connection goes to that checked
/// address (no second lookup that could answer differently).
/// </summary>
public static class ImapEndpointGuard
{
    /// <summary>Ports a public server may use: IMAPS and IMAP with STARTTLS. A listed <c>host:port</c> may use its port.</summary>
    public static readonly int[] PublicPorts = [993, 143];

    public static async Task<IPAddress[]> ResolveAsync(string host, int port, ImapSettings settings, CancellationToken ct)
    {
        host = host.Trim();
        var listed = settings.IsListed(host, port);
        if (!listed && !PublicPorts.Contains(port))
            throw new MailSourceException($"Port {port} is not an IMAP port. Use 993 (TLS) or 143 (STARTTLS), or ask the server owner to list this host.", permanent: true);

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal)) addresses = [literal];
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, ct);
            }
            catch (SocketException)
            {
                addresses = [];
            }
        }
        addresses = [.. addresses.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).Distinct()];
        // One message for "no such name" and "an internal name", so the test cannot map the internal DNS (review L6).
        if (addresses.Length == 0 || (!listed && addresses.Any(a => !IsPublic(a))))
            throw new MailSourceException(
                "The IMAP server was not found on the internet. Check the host name. A server on your own network must be allowed by the server owner (TALENT_RESERVOIR_IMAP_PRIVATE_HOSTS).",
                permanent: addresses.Length > 0);
        return addresses;
    }

    /// <summary>A globally routable unicast address: not loopback, private, shared, link-local, multicast or reserved.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0                                    // "this" network
                     || b[0] == 10                                // private
                     || (b[0] == 100 && b[1] >= 64 && b[1] < 128) // shared (CGNAT)
                     || b[0] == 127
                     || (b[0] == 169 && b[1] == 254)              // link-local, cloud metadata
                     || (b[0] == 172 && b[1] >= 16 && b[1] < 32)  // private (Docker's default range)
                     || (b[0] == 192 && b[1] == 0 && b[2] == 0)   // IETF protocol assignments
                     || (b[0] == 192 && b[1] == 0 && b[2] == 2)   // documentation
                     || (b[0] == 192 && b[1] == 88 && b[2] == 99) // 6to4 relay anycast (deprecated)
                     || (b[0] == 192 && b[1] == 168)              // private
                     || (b[0] == 198 && (b[1] == 18 || b[1] == 19)) // benchmarking
                     || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                     || (b[0] == 203 && b[1] == 0 && b[2] == 113)
                     || b[0] >= 224);                             // multicast, reserved, broadcast
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any)) return false;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal) return false;
            var b = address.GetAddressBytes();
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // documentation
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return false; // NAT64: could reach IPv4 private space
            if (b[0] == 0x20 && b[1] == 0x02) return false;                                  // 6to4: embeds an IPv4 address
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] < 0x02) return false;                   // 2001::/23 IETF: Teredo, ORCHID, …
            return (b[0] & 0xE0) == 0x20; // global unicast 2000::/3
        }
        return false;
    }
}
