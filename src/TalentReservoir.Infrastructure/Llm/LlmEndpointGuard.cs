using System.Net;
using System.Net.Sockets;
using TalentReservoir.Infrastructure.Mail;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>
/// Where the Worker may send CV text (ADR 0030). An admin types the provider's base URL, so it could name an internal
/// service: it must be a public https name, unless the server owner lists the host (TALENT_RESERVOIR_LLM_PRIVATE_HOSTS),
/// e.g. a model server on the office LAN. A listed host may also use plain http. At connect time the name is resolved
/// once, every address must be public unless the host is listed, and the connection goes to the checked address.
/// </summary>
/// <summary>The guard refused the destination: a settings problem, not an outage (never retried as one).</summary>
public sealed class LlmEndpointRefusedException(string message) : HttpRequestException(message);

public static class LlmEndpointGuard
{
    public const string Setting = "TALENT_RESERVOIR_LLM_PRIVATE_HOSTS";
    public const int MaxAddresses = 3;
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Listed with this port, or without a port and on the scheme's default port (80 or 443).</summary>
    public static bool IsListed(IReadOnlyList<ImapPrivateHost> listed, string host, int port, bool defaultPort)
    {
        host = host.Trim().Trim('[', ']').ToLowerInvariant();
        return listed.Any(h => h.Host == host && (h.Port is { } p ? p == port : defaultPort));
    }

    public static bool IsListed(IReadOnlyList<ImapPrivateHost> listed, Uri url) => IsListed(listed, url.Host, url.Port, url.IsDefaultPort);

    /// <summary>Why this base URL may not be used, or null. Checked by the API on save and by the Worker before each use.</summary>
    public static string? Problem(IReadOnlyList<ImapPrivateHost> listed, string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(u.UserInfo) || !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment))
            return "Use an https:// URL without user name, query or fragment.";
        if (IsListed(listed, u)) return null; // the server owner allowed it, http included
        var host = u.IdnHost.TrimEnd('.'); // "postgres." and "localhost." are internal names too (review L1)
        var internalName = u.HostNameType != UriHostNameType.Dns || IPAddress.TryParse(host, out _) || !host.Contains('.', StringComparison.Ordinal)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
        if (internalName)
            return $"IP addresses, local and internal names are allowed only when the server owner lists them in .env ({Setting}=host:port) and reruns the install script.";
        if (u.Scheme != Uri.UriSchemeHttps)
            return $"Use https://. Plain http:// is allowed only for a server the server owner lists in .env ({Setting}=host:port).";
        return null;
    }

    /// <summary>The Worker's connect step: resolve once, refuse non-public addresses of unlisted hosts, connect to the checked address.</summary>
    public static async ValueTask<Stream> ConnectAsync(IReadOnlyList<ImapPrivateHost> listed, DnsEndPoint target, CancellationToken ct)
    {
        // The scheme's default port is not known here: a host listed without a port is allowed on 80 and 443.
        var isListed = IsListed(listed, target.Host, target.Port, target.Port is 80 or 443);
        IPAddress[] addresses;
        if (IPAddress.TryParse(target.Host.Trim('[', ']'), out var literal)) addresses = [literal];
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(target.Host, ct);
            }
            catch (SocketException)
            {
                addresses = [];
            }
        }
        addresses = [.. addresses.Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).Distinct()];
        // One message for "no such name" and "an internal address", so a test cannot map the internal network.
        if (addresses.Length == 0 || (!isListed && addresses.Any(a => !ImapEndpointGuard.IsPublic(a))))
            throw new LlmEndpointRefusedException(
                $"The AI provider's address was not found on the internet. A server on your own network must be listed by the server owner ({Setting}).");

        foreach (var address in addresses.Take(MaxAddresses))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(new IPEndPoint(address, target.Port), timeout.Token); // the checked address, not a new lookup
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("The AI provider did not answer. Check the address and port.");
    }
}
