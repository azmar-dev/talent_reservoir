using TalentReservoir.Domain.Mail;

namespace TalentReservoir.Application.Mail;

/// <summary>
/// A provider of CV mailboxes (doc 03 §1). Every implementation is read-only (rule 6): it never deletes, moves
/// or marks messages. Runs in the Worker only (ADR 0003).
/// </summary>
public interface IMailSource
{
    MailSourceKind Kind { get; }

    /// <summary>
    /// One page of new or changed messages from <paramref name="state"/> (null: start from the beginning).
    /// The caller stores the page and <see cref="SyncBatch.NextState"/> together, then calls again while
    /// <see cref="SyncBatch.HasMore"/>, so an interrupted sync resumes where it stopped.
    /// </summary>
    Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct);

    /// <summary>File attachments of a message, including those inside attached emails (depth ≤ 2).</summary>
    Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct);

    /// <summary>Streams one attachment's bytes. The caller disposes the stream and enforces size limits.</summary>
    Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct);

    Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct);
}

/// <summary>A source's decrypted settings. Never logged (it holds credentials).</summary>
public sealed record MailSourceConfig(Guid SourceId, MailSourceKind Kind, string Address, string Folder, MailCredentials Credentials,
    ImapServer? Imap = null)
{
    public override string ToString() => $"MailSourceConfig {{ SourceId = {SourceId}, Kind = {Kind} }}";
}

/// <summary>An IMAP server (ADR 0022). <see cref="CertificatePin"/>: SHA-256 (hex) of the one certificate to accept, or null.</summary>
public sealed record ImapServer(string Host, int Port, ImapSecurity Security, string Username, string? CertificatePin)
{
    public override string ToString() => $"ImapServer {{ Host = {Host}, Port = {Port}, Security = {Security} }}"; // no user name (rule 9)
}

/// <summary>
/// Credentials for any source kind. Graph uses TenantId, ClientId and either a client secret or a PKCS#12
/// certificate (preferred, doc 03 §1.1). Only the secret fields are stored encrypted (<see cref="MailSecret"/>);
/// the ids are plain columns.
/// </summary>
public sealed record MailCredentials
{
    public string? TenantId { get; init; }
    public string? ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public string? CertificatePfxBase64 { get; init; }
    public string? CertificatePassword { get; init; }

    public MailAuthMethod AuthMethod { get; init; } = MailAuthMethod.AppCredentials;

    /// <summary>Google service account: its RSA private key (PEM) and key id. ClientId holds its email.</summary>
    public string? PrivateKeyPem { get; init; }
    public string? PrivateKeyId { get; init; }

    /// <summary>Google OAuth consent: the refresh token. ClientId/ClientSecret are the OAuth client's.</summary>
    public string? RefreshToken { get; init; }

    /// <summary>IMAP: the (app) password.</summary>
    public string? Password { get; init; }

    public override string ToString() => "MailCredentials { *** }";
}

/// <summary>The encrypted part of a source's credentials.</summary>
public sealed record MailSecret
{
    public string? ClientSecret { get; init; }
    public string? CertificatePfxBase64 { get; init; }
    public string? CertificatePassword { get; init; }
    public string? PrivateKeyPem { get; init; }
    public string? PrivateKeyId { get; init; }
    public string? RefreshToken { get; init; }
    public string? Password { get; init; }

    public override string ToString() => "MailSecret { *** }";
}

/// <summary>A Google OAuth consent in progress (encrypted; the API may read it, unlike <see cref="MailSecret"/>).</summary>
public sealed record MailAuthPending
{
    public string? Verifier { get; init; }
    public string? Code { get; init; }

    public override string ToString() => "MailAuthPending { *** }";
}

public sealed record SyncBatch(IReadOnlyList<RemoteMessage> Messages, string? NextState, bool HasMore);

/// <summary>A message's headers as the provider reports them. <see cref="ReceivedAt"/> is the provider's receipt time.</summary>
public sealed record RemoteMessage(
    string ProviderMessageId,
    string? InternetMessageId,
    DateTimeOffset ReceivedAt,
    string? FromAddress,
    string? FromName,
    string? Subject,
    string? BodyPreview,
    bool HasAttachments)
{
    /// <summary>Ids only: sender, subject and preview are personal data (rule 9).</summary>
    public override string ToString() => $"RemoteMessage {{ ProviderMessageId = {ProviderMessageId} }}";
}

/// <param name="Id">Opaque id to pass back to <see cref="IMailSource.OpenAttachmentAsync"/>.</param>
/// <param name="Nested">True when it came from inside an attached email.</param>
public sealed record RemoteAttachment(string Id, string Name, string? ContentType, long Size, bool IsInline, bool Nested)
{
    /// <summary>No file name: it can carry personal data (rule 9).</summary>
    public override string ToString() => $"RemoteAttachment {{ Id = {Id}, Size = {Size} }}";
}

/// <param name="UntrustedCertificate">IMAP: SHA-256 of a server certificate the system does not trust, so the admin can pin it.</param>
public sealed record ConnectionTestResult(bool Ok, string Message, string? UntrustedCertificate = null);

/// <summary>
/// A failure with a message that is safe to show to admins and store in <c>last_error</c> (no secrets, no
/// message content). <see cref="Permanent"/> errors (bad credentials, missing mailbox) need an admin to act.
/// </summary>
public class MailSourceException(string safeMessage, bool permanent = false, Exception? inner = null) : Exception(safeMessage, inner)
{
    public bool Permanent { get; } = permanent;
}
