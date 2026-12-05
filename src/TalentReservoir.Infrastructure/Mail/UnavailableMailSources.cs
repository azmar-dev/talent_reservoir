using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;

namespace TalentReservoir.Infrastructure.Mail;

/// <summary>Placeholder until Phase 13 (doc 10): the generic IMAP source.</summary>
public abstract class UnavailableMailSource : IMailSource
{
    public abstract MailSourceKind Kind { get; }

    private MailSourceException NotYet() => new($"{Kind} sources are not available yet.", permanent: true);

    public Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct) => throw NotYet();
    public Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct) => throw NotYet();
    public Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct) => throw NotYet();
    public Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct) => Task.FromResult(new ConnectionTestResult(false, NotYet().Message));
}

public sealed class ImapMailSource : UnavailableMailSource
{
    public override MailSourceKind Kind => MailSourceKind.Imap;
}
