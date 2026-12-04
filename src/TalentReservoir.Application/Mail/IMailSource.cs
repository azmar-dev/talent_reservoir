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
public sealed record MailSourceConfig(Guid SourceId, MailSourceKind Kind, string Address, string Folder, MailCredentials Credentials)
{
    public override string ToString() => $"MailSourceConfig {{ SourceId = {SourceId}, Kind = {Kind} }}";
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

    public override string ToString() => "MailCredentials { *** }";
}

/// <summary>The encrypted part of a source's credentials.</summary>
public sealed record MailSecret
{
    public string? ClientSecret { get; init; }
    public string? CertificatePfxBase64 { get; init; }
    public string? CertificatePassword { get; init; }

    public override string ToString() => "MailSecret { *** }";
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

public sealed record ConnectionTestResult(bool Ok, string Message);

/// <summary>
/// A failure with a message that is safe to show to admins and store in <c>last_error</c> (no secrets, no
/// message content). <see cref="Permanent"/> errors (bad credentials, missing mailbox) need an admin to act.
/// </summary>
public sealed class MailSourceException(string safeMessage, bool permanent = false, Exception? inner = null) : Exception(safeMessage, inner)
{
    public bool Permanent { get; } = permanent;
}
