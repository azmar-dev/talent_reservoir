using System.Net;
using System.Net.Sockets;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Mail;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// Where the Worker may open an SMTP connection that an admin typed in (ADR 0029, as <see cref="ImapEndpointGuard"/>
/// for IMAP): a public address on a submission port, unless the server owner lists the host
/// (TALENT_RESERVOIR_SMTP_PRIVATE_HOSTS). The host is resolved once and the connection goes to the checked address.
/// </summary>
public static class SmtpEndpointGuard
{
    /// <summary>Submission with STARTTLS (587), implicit TLS (465) and relay (25). A listed <c>host:port</c> may use its port.</summary>
    public static readonly int[] PublicPorts = [587, 465, 25];

    public const int MaxAddresses = 3;
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    public static bool IsListed(IReadOnlyList<ImapPrivateHost> listed, string host, int port)
    {
        host = host.Trim().ToLowerInvariant();
        return listed.Any(h => h.Host == host && (h.Port is { } p ? p == port : PublicPorts.Contains(port)));
    }

    /// <summary>What the API can check without contacting the server: the port, and private address literals or internal names.</summary>
    public static string? FormError(IReadOnlyList<ImapPrivateHost> listed, string host, int port, out string field)
    {
        host = host.Trim();
        field = "smtpHost";
        if (IsListed(listed, host, port)) return null;
        if (!PublicPorts.Contains(port))
        {
            field = "smtpPort";
            return "Use port 587 (STARTTLS), 465 (TLS) or 25. Other ports need the server owner to list this host with its port.";
        }
        if (IPAddress.TryParse(host, out var ip) && !ImapEndpointGuard.IsPublic(ip))
            return "This is a private or internal address. The server owner must list it (TALENT_RESERVOIR_SMTP_PRIVATE_HOSTS).";
        if (!host.Contains('.', StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return "This looks like an internal host name. The server owner must list it (TALENT_RESERVOIR_SMTP_PRIVATE_HOSTS).";
        return null;
    }

    public static async Task<Socket> ConnectAsync(IReadOnlyList<ImapPrivateHost> listed, string host, int port, CancellationToken ct)
    {
        host = host.Trim();
        var isListed = IsListed(listed, host, port);
        if (!isListed && !PublicPorts.Contains(port))
            throw new EmailSendException($"Port {port} is not an SMTP submission port.", serverDown: true);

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
        // One message for "no such name" and "an internal name", so a test cannot map the internal DNS.
        if (addresses.Length == 0 || (!isListed && addresses.Any(a => !ImapEndpointGuard.IsPublic(a))))
            throw new EmailSendException(
                "The SMTP server was not found on the internet. Check the host name. A server on your own network must be listed by the server owner (TALENT_RESERVOIR_SMTP_PRIVATE_HOSTS).",
                serverDown: true);

        // A few addresses only, so a host with many dead addresses cannot hold the Worker (review M2).
        foreach (var address in addresses.Take(MaxAddresses))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token); // the checked address, not a new lookup
                return socket;
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
            }
        }
        throw new EmailSendException("The SMTP server did not answer. Check the host and port.", serverDown: true);
    }
}
