using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit.IO;
using MimeKit.IO.Filters;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>
/// A generic IMAP mailbox (doc 03 §1.3, ADR 0022), with MailKit.
/// <list type="bullet">
/// <item>Read-only (rule 6): the folder is opened with EXAMINE (<see cref="FolderAccess.ReadOnly"/>) and content is
/// fetched with <c>BODY.PEEK[…]</c> only. Nothing here calls STORE, COPY, MOVE, EXPUNGE or APPEND (an architecture test
/// checks it).</item>
/// <item>No MIME parsing (rule 1): the server reports the envelope and the body structure; attachments are fetched part
/// by part and only their transfer encoding (base64, quoted-printable) is undone. The preview for job-code matching is
/// the first 4 KB of the text part.</item>
/// <item>TLS always (993 or STARTTLS, never plain); the host is checked by <see cref="ImapEndpointGuard"/>; a pinned
/// certificate replaces the system's trust for that one server.</item>
/// <item>Sync position: UIDVALIDITY and the last UID. A new UIDVALIDITY rescans the folder; the syncer matches the mail
/// it already has by Message-ID and sender. Ids are <c>tag:uidvalidity:uid</c>, the tag naming the server, user and
/// folder, because UIDVALIDITY is only unique per folder on one server (review M2).</item>
/// <item>Every server call has a deadline, and every failure leaves as a <see cref="MailSourceException"/> with fixed
/// text: a server's own messages can echo addresses and subjects (rule 9, review M3/M4).</item>
/// </list>
/// One connection is kept for the life of the instance (a sync pass or an attachment pass) and closed on dispose.
/// </summary>
public sealed partial class ImapMailSource(ImapSettings settings) : IMailSource, IDisposable
{
    public const int PageSize = 100;
    public const long MaxAttachmentBytes = 25L * 1024 * 1024;
    private const int PreviewBytes = 4096;
    private const int MaxNestedDepth = 2;
    private const int MaxParts = 500;
    /// <summary>The raw (transfer-encoded) bytes fetched for one attachment: base64 of the cap, with line breaks.</summary>
    public const int MaxEncodedBytes = (int)(MaxAttachmentBytes / 3 * 4 / 76 * 78) + 64 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CallDeadline = TimeSpan.FromMinutes(5);

    private Session? _session;
    private readonly Dictionary<string, List<RemoteAttachment>> _listed = new(StringComparer.Ordinal);

    public MailSourceKind Kind => MailSourceKind.Imap;

    // ---- IMailSource -------------------------------------------------------------------------------

    public Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct) =>
        GuardAsync(async t =>
        {
            var folder = await OpenAsync(config, t);
            var tag = Tag(config);
            var position = ImapSyncState.Parse(state);
            var renumbered = position.UidValidity != 0 && position.UidValidity != folder.UidValidity;
            var lastUid = position.UidValidity == folder.UidValidity ? position.LastUid : 0u; // renumbered: read it all again
            // While a renumbered folder is read again, mail without a Message-ID cannot be matched to what is stored (or
            // was erased): what the server received before the last read is skipped (review L8).
            var rescanBefore = renumbered ? position.ReadAt : position.RescanBefore;

            var uids = new List<UniqueId>();
            if (lastUid < uint.MaxValue)
            {
                var query = lastUid == 0 ? SearchQuery.All : SearchQuery.Uids(new UniqueIdRange(new UniqueId(lastUid + 1), UniqueId.MaxValue));
                // "n:*" always matches the newest message, even below n: filter.
                uids = [.. (await folder.SearchAsync(query, t)).Where(u => u.IsValid && u.Id > lastUid).OrderBy(u => u.Id)];
            }
            var page = uids.Take(PageSize).ToList();
            var messages = new List<RemoteMessage>();
            foreach (var s in await SummariesAsync(folder, page, t))
            {
                if (await ToMessageAsync(folder, config.SourceId, tag, s, t) is not { } message) continue;
                if (message.InternetMessageId is null && rescanBefore is { } before && message.ReceivedAt < before) continue;
                messages.Add(message);
            }
            var hasMore = uids.Count > page.Count;
            var next = new ImapSyncState(folder.UidValidity, page.Count > 0 ? page[^1].Id : lastUid,
                DateTimeOffset.UtcNow, hasMore || page.Count > 0 ? rescanBefore : null);
            return new SyncBatch(messages, next.ToJson(), hasMore);
        }, ct);

    public Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct) =>
        GuardAsync<IReadOnlyList<RemoteAttachment>>(async t =>
        {
            if (_listed.TryGetValue(config.SourceId + "|" + messageId, out var known)) return known; // from the page just fetched
            var (folder, uid) = await LocateAsync(config, messageId, t);
            var summary = await StructureAsync(folder, uid, t);
            return Attachments(summary.Body);
        }, ct);

    public Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct) =>
        GuardAsync<Stream>(async t =>
        {
            var (folder, uid) = await LocateAsync(config, messageId, t);
            var summary = await StructureAsync(folder, uid, t);
            var part = Walk(summary.Body).Select(p => p.Part).OfType<BodyPartBasic>().FirstOrDefault(p => Section(p) == attachmentId)
                       ?? throw new MailSourceException("The attachment no longer exists in the mailbox.", permanent: true);
            if (part.Octets > MaxEncodedBytes)
                throw new MailSourceException("The attachment is too large.", permanent: true);
            // BODY.PEEK[section]<0.n>: at most one byte past the cap is sent, whatever the structure claimed (review M4).
            byte[] encoded;
            await using (var raw = await folder.GetStreamAsync(uid, attachmentId, 0, MaxEncodedBytes + 1, t))
            {
                using var copy = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await raw.ReadAsync(buffer, t)) > 0)
                {
                    if (copy.Length + read > MaxEncodedBytes) throw new MailSourceException("The attachment is too large.", permanent: true);
                    copy.Write(buffer, 0, read);
                }
                encoded = copy.ToArray();
            }
            using var source = new MemoryStream(encoded, writable: false);
            var decoded = await DecodeAsync(source, part.ContentTransferEncoding, MaxAttachmentBytes, t)
                          ?? throw new MailSourceException("The attachment is too large.", permanent: true);
            return new MemoryStream(decoded, writable: false);
        }, ct);

    public async Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct)
    {
        try
        {
            var count = await GuardAsync(async t => (await OpenAsync(config, t)).Count, ct);
            return new ConnectionTestResult(true, $"Connected. The folder holds {count} message(s).");
        }
        catch (UntrustedCertificateException e)
        {
            return new ConnectionTestResult(false, e.Message, e.Fingerprint);
        }
        catch (MailSourceException e)
        {
            return new ConnectionTestResult(false, e.Message);
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
    }

    /// <summary>
    /// Runs one call against the server with a deadline (a server that trickles bytes must not hold the Worker), and
    /// turns every failure into a <see cref="MailSourceException"/> with fixed text. A broken connection is dropped.
    /// </summary>
    private async Task<T> GuardAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CallDeadline);
        try
        {
            return await call(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Dispose();
            throw new MailSourceException("The IMAP server was too slow to answer.");
        }
        catch (MailSourceException)
        {
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Dispose();
            throw Translate(e, null, false);
        }
    }

    // ---- connection --------------------------------------------------------------------------------

    private sealed class Session(ImapClient client, IMailFolder folder, string key) : IDisposable
    {
        public ImapClient Client { get; } = client;
        public IMailFolder Folder { get; } = folder;
        public string Key { get; } = key;

        public void Dispose()
        {
            try
            {
                Client.Timeout = 5000; // a stalled server must not hold the dispose
                if (Client.IsConnected) Client.Disconnect(quit: true);
            }
            catch (Exception e) when (e is IOException or ImapProtocolException or SocketException or OperationCanceledException) { }
            Client.Dispose();
        }
    }

    /// <summary>Thrown when the server's certificate is not trusted; carries its SHA-256 so the admin can pin it.</summary>
    private sealed class UntrustedCertificateException(string fingerprint, bool pinned)
        : MailSourceException(pinned
            ? $"The server's certificate changed: it is no longer the trusted one. Its SHA-256 is now {Format(fingerprint)}. Check it with the server's administrator before trusting it."
            : $"The server's certificate is not trusted by this system. Its SHA-256 is {Format(fingerprint)}. If this is your own server or Proton Mail Bridge, check the fingerprint and trust that certificate.",
            permanent: true)
    {
        public string Fingerprint { get; } = fingerprint;
    }

    private async Task<IMailFolder> OpenAsync(MailSourceConfig config, CancellationToken ct)
    {
        var server = config.Imap ?? throw new MailSourceException("The IMAP server settings are missing.", permanent: true);
        var key = $"{config.SourceId}|{server.Host}|{server.Port}|{server.Security}|{server.Username}|{server.CertificatePin}|{config.Folder}";
        if (_session is { } open && open.Key == key && open.Client.IsConnected && open.Client.IsAuthenticated && open.Folder.IsOpen)
            return open.Folder;
        Dispose();
        _listed.Clear();

        var addresses = await ImapEndpointGuard.ResolveAsync(server.Host, server.Port, settings, ct);
        string? presented = null;
        var rejected = false;
        var client = new ImapClient
        {
            Timeout = (int)Timeout.TotalMilliseconds,
            CheckCertificateRevocation = false, // as the platform's HttpClient; revocation hosts are outside the egress list
        };
        client.ServerCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null) return false;
            presented = Fingerprint(certificate);
            // A pin replaces the system's trust for this server; without one, the system decides.
            var trusted = server.CertificatePin is { } pin
                ? CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(presented), Encoding.ASCII.GetBytes(pin.ToUpperInvariant()))
                : errors == SslPolicyErrors.None;
            rejected = !trusted;
            return trusted;
        };
        try
        {
            var socket = await ConnectSocketAsync(addresses, server.Port, ct);
            await client.ConnectAsync(socket, server.Host, server.Port,
                server.Security == ImapSecurity.Tls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct);
            if (!client.IsSecure) throw new MailSourceException("The connection is not encrypted.", permanent: true);
            client.AuthenticationMechanisms.Remove("XOAUTH2");
            client.AuthenticationMechanisms.Remove("OAUTHBEARER");
            await client.AuthenticateAsync(server.Username, config.Credentials.Password ?? "", ct);

            var folder = string.Equals(config.Folder.Trim(), "INBOX", StringComparison.OrdinalIgnoreCase)
                ? client.Inbox
                : await client.GetFolderAsync(config.Folder.Trim(), ct);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct); // EXAMINE: nothing in the folder can change
            _session = new Session(client, folder, key);
            return folder;
        }
        catch (Exception e)
        {
            client.Dispose();
            throw Translate(e, rejected ? presented : null, server.CertificatePin is not null);
        }
    }

    private static async Task<Socket> ConnectSocketAsync(IPAddress[] addresses, int port, CancellationToken ct)
    {
        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                await socket.ConnectAsync(new IPEndPoint(address, port), timeout.Token); // the checked address, not a new lookup
                return socket;
            }
            catch (SocketException e)
            {
                socket.Dispose();
                last = e;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
            }
        }
        throw new MailSourceException("The IMAP server did not answer. Check the host and port.", inner: last);
    }

    /// <summary>
    /// A safe message for admins and <c>last_error</c>: never the server's own text, which can echo input. Protocol and
    /// command errors do not keep the original exception, whose message can quote a sender or subject (rule 9).
    /// </summary>
    private static Exception Translate(Exception e, string? presented, bool pinned) => e switch
    {
        MailSourceException m => m,
        SslHandshakeException when presented is not null => new UntrustedCertificateException(presented, pinned),
        SslHandshakeException => new MailSourceException("The secure connection could not be set up. Check the port and the security setting.", true, e),
        NotSupportedException when e.Message.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase)
            => new MailSourceException("The server does not offer STARTTLS on this port. Use TLS on port 993.", true, e),
        AuthenticationException => new MailSourceException("The server refused the user name or password. Most providers need an app password.", true, e),
        FolderNotFoundException => new MailSourceException("The folder was not found. Check its name (for example INBOX).", true, e),
        ImapCommandException => new MailSourceException("The server refused a read command."),
        OperationCanceledException => e,
        ImapProtocolException => new MailSourceException("The IMAP server sent a reply that could not be read."),
        IOException or SocketException or TimeoutException => new MailSourceException("The connection to the IMAP server failed.", inner: e),
        _ => new MailSourceException("The IMAP server could not be read."),
    };

    private static string Fingerprint(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>AA:BB:… for reading aloud and comparing.</summary>
    public static string Format(string hex) => string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));

    // ---- messages ---------------------------------------------------------------------------------

    private async Task<(IMailFolder Folder, UniqueId Uid)> LocateAsync(MailSourceConfig config, string messageId, CancellationToken ct)
    {
        var folder = await OpenAsync(config, ct);
        if (ParseId(messageId) is not var (tag, validity, uid))
            throw new MailSourceException("The message id is not an IMAP id.", permanent: true);
        // Read from another server, account or folder: these numbers mean nothing here (review M2).
        if (!string.Equals(tag, Tag(config), StringComparison.Ordinal))
            throw new MailSourceException("The message was read from another server or folder.", permanent: true);
        // Renumbered since: the next sync matches the stored mail to the new numbers; try again after it.
        if (validity != folder.UidValidity)
            throw new MailSourceException("The folder was renumbered by the server. The message is found again at the next sync.");
        return (folder, new UniqueId(validity, uid));
    }

    private static async Task<IMessageSummary> StructureAsync(IMailFolder folder, UniqueId uid, CancellationToken ct)
    {
        var found = await folder.FetchAsync([uid], new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure), ct);
        return found.FirstOrDefault(s => s.UniqueId.Id == uid.Id)
               ?? throw new MailSourceException("The message no longer exists in the mailbox.", permanent: true);
    }

    /// <summary>
    /// The server, account and folder a message was read from, as 8 hex digits. UIDVALIDITY is only unique per folder
    /// on one server, so an id must not be resolved after the source points elsewhere (review M2). The port and the
    /// security setting are not part of it: they reach the same mailbox.
    /// </summary>
    public static string Tag(MailSourceConfig config)
    {
        var server = config.Imap ?? throw new MailSourceException("The IMAP server settings are missing.", permanent: true);
        var key = $"{server.Host.Trim().ToLowerInvariant()}\n{server.Username.Trim().ToLowerInvariant()}\n{config.Folder.Trim()}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 4));
    }

    public static string MessageId(string tag, uint validity, uint uid) =>
        tag + ":" + validity.ToString(CultureInfo.InvariantCulture) + ":" + uid.ToString(CultureInfo.InvariantCulture);

    public static (string Tag, uint Validity, uint Uid)? ParseId(string id) =>
        id.Split(':') is [var tag, var v, var u]
        && tag.Length == 8 && tag.All(char.IsAsciiHexDigitLower)
        && uint.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var validity)
        && uint.TryParse(u, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) && uid > 0
            ? (tag, validity, uid) : null;

    /// <summary>
    /// The page's envelopes and structures. If the server refuses the page (one message it cannot describe), each
    /// message is asked for alone and the ones it refuses are skipped, so one bad message does not block the mailbox.
    /// </summary>
    private static async Task<IEnumerable<IMessageSummary>> SummariesAsync(IMailFolder folder, List<UniqueId> page, CancellationToken ct)
    {
        if (page.Count == 0) return [];
        var request = new FetchRequest(
            MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.BodyStructure | MessageSummaryItems.InternalDate);
        try
        {
            return (await folder.FetchAsync(page, request, ct)).OrderBy(s => s.UniqueId.Id);
        }
        catch (ImapCommandException)
        {
            var one = new List<IMessageSummary>();
            foreach (var uid in page)
            {
                try
                {
                    one.AddRange(await folder.FetchAsync([uid], request, ct));
                }
                catch (ImapCommandException) { } // skipped: the server cannot describe it
            }
            return one.OrderBy(s => s.UniqueId.Id);
        }
    }

    /// <summary>One message's fields; a malformed one is skipped rather than failing the page (ADR 0009 H1).</summary>
    private async Task<RemoteMessage?> ToMessageAsync(IMailFolder folder, Guid sourceId, string tag, IMessageSummary s, CancellationToken ct)
    {
        if (!s.UniqueId.IsValid) return null;
        var id = MessageId(tag, folder.UidValidity, s.UniqueId.Id);
        var hasAttachments = true;
        try
        {
            var attachments = Attachments(s.Body);
            _listed[sourceId + "|" + id] = attachments;
            hasAttachments = attachments.Count > 0;
        }
        catch (MailSourceException)
        {
            // Too many parts: not cached, so the attachment stage lists it again and reports the failure (review L1).
        }
        var envelope = s.Envelope;
        var from = envelope?.From?.Mailboxes.FirstOrDefault();
        var messageId = envelope?.MessageId is { Length: > 0 } mid ? (mid.StartsWith('<') ? mid : "<" + mid + ">") : null;
        return new RemoteMessage(
            id,
            MailText.Clean(messageId, MailMessage.MaxInternetIdLength),
            s.InternalDate ?? envelope?.Date ?? DateTimeOffset.UnixEpoch,
            MailText.Clean(from?.Address, MailMessage.MaxAddressLength),
            MailText.Clean(string.IsNullOrWhiteSpace(from?.Name) ? null : from.Name, MailMessage.MaxNameLength),
            MailText.Clean(envelope?.Subject, MailMessage.MaxSubjectLength),
            await PreviewAsync(folder, s, ct),
            hasAttachments);
    }

    /// <summary>
    /// The start of the text part, for job-code matching: at most 4 KB fetched (BODY.PEEK[section]&lt;0.4096&gt;), its
    /// transfer encoding undone, its charset applied; HTML loses its tags. A failure gives no preview, not a failed page.
    /// </summary>
    private static async Task<string?> PreviewAsync(IMailFolder folder, IMessageSummary s, CancellationToken ct)
    {
        var part = (BodyPartText?)s.TextBody ?? s.HtmlBody;
        if (part is null) return null;
        try
        {
            await using var raw = await folder.GetStreamAsync(s.UniqueId, Section(part), 0, PreviewBytes, ct);
            var bytes = await DecodeAsync(raw, part.ContentTransferEncoding, PreviewBytes, ct, truncate: true);
            if (bytes is null) return null;
            Encoding encoding;
            try { encoding = part.ContentType.CharsetEncoding ?? Encoding.UTF8; }
            catch (Exception e) when (e is ArgumentException or NotSupportedException) { encoding = Encoding.UTF8; }
            var text = encoding.GetString(bytes);
            if (part.IsHtml) text = WebUtility.HtmlDecode(Tags().Replace(Scripts().Replace(text, " "), " "));
            return MailText.Clean(Spaces().Replace(text, " ").Trim(), MailMessage.MaxSnippetLength);
        }
        catch (Exception e) when (e is ImapCommandException or IOException or DecoderFallbackException or ArgumentException or RegexMatchTimeoutException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?(</\1\s*>|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex Scripts();

    [GeneratedRegex(@"<[^>]{0,2000}>?", RegexOptions.None, 1000)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Spaces();

    /// <summary>Undoes base64 or quoted-printable (other encodings pass through); null when over the cap, unless truncating.</summary>
    private static async Task<byte[]?> DecodeAsync(Stream raw, string? transferEncoding, long cap, CancellationToken ct, bool truncate = false)
    {
        using var filtered = new FilteredStream(raw);
        if (!string.IsNullOrWhiteSpace(transferEncoding)) filtered.Add(DecoderFilter.Create(transferEncoding.Trim()));
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await filtered.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + read > cap)
            {
                if (!truncate) return null;
                output.Write(buffer, 0, (int)(cap - output.Length));
                break;
            }
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    // ---- structure -------------------------------------------------------------------------------

    /// <summary>The IMAP section of a part; the single body of a non-multipart message is part 1 (RFC 3501 §6.4.5).</summary>
    private static string Section(BodyPart part) => string.IsNullOrEmpty(part.PartSpecifier) ? "1" : part.PartSpecifier;

    /// <summary>Files in the message, including those inside attached emails (depth ≤ 2), as the server describes them.</summary>
    public static List<RemoteAttachment> Attachments(BodyPart? body)
    {
        var result = new List<RemoteAttachment>();
        foreach (var (part, depth) in Walk(body))
        {
            if (part is not BodyPartBasic basic || part is BodyPartMessage) continue; // an attached email: its files are listed instead
            var name = basic.FileName;
            if (string.IsNullOrWhiteSpace(name)) continue;
            var encoded = (long)basic.Octets;
            var size = string.Equals(basic.ContentTransferEncoding, "base64", StringComparison.OrdinalIgnoreCase) ? encoded / 4 * 3 : encoded;
            var mime = part.ContentType?.MimeType;
            result.Add(new RemoteAttachment(
                Section(basic),
                MailText.Clean(name, 255) ?? "attachment",
                mime is { Length: <= 255 } ? MailText.Clean(mime, 255) : null,
                size,
                string.Equals(basic.ContentDisposition?.Disposition, "inline", StringComparison.OrdinalIgnoreCase),
                depth > 0));
        }
        return result;
    }

    /// <summary>Every part, with how many attached emails deep it sits. Bounded in depth and count.</summary>
    private static IEnumerable<(BodyPart Part, int Depth)> Walk(BodyPart? root)
    {
        if (root is null) yield break;
        var stack = new Stack<(BodyPart, int, int)>();
        stack.Push((root, 0, 0));
        var seen = 0;
        while (stack.Count > 0)
        {
            var (part, depth, level) = stack.Pop();
            if (++seen > MaxParts) throw new MailSourceException("The message has too many parts.", permanent: true);
            yield return (part, depth);
            if (level > 12) continue;
            switch (part)
            {
                case BodyPartMultipart multipart:
                    foreach (var child in multipart.BodyParts.Reverse()) stack.Push((child, depth, level + 1));
                    break;
                case BodyPartMessage message when depth + 1 <= MaxNestedDepth && message.Body is { } inner:
                    stack.Push((inner, depth + 1, level + 1));
                    break;
            }
        }
    }
}

/// <summary>
/// An IMAP source's position: the folder's UIDVALIDITY and the last UID stored; when the folder was last read; and,
/// while a renumbered folder is read again, the time before which mail without a Message-ID was already read.
/// </summary>
public sealed record ImapSyncState(uint UidValidity, uint LastUid, DateTimeOffset? ReadAt = null, DateTimeOffset? RescanBefore = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static ImapSyncState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new ImapSyncState(0, 0);
        try
        {
            return JsonSerializer.Deserialize<ImapSyncState>(json, Json) ?? new ImapSyncState(0, 0);
        }
        catch (JsonException)
        {
            return new ImapSyncState(0, 0); // unreadable: read the folder again; stored mail is skipped
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}
