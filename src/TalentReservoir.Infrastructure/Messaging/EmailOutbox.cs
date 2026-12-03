using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>Queues a system email in the current unit of work; the Worker sends it (ADR 0003).</summary>
public sealed class EmailOutbox(AppDbContext db, IClock clock, IIdGenerator ids)
{
    public void Enqueue(Guid? orgId, string toAddress, RenderedEmail email)
    {
        if (!EmailAddressRules.IsValid(toAddress))
            throw new ArgumentException("Not a deliverable email address.", nameof(toAddress));
        var now = clock.UtcNow;
        db.SystemEmails.Add(new SystemEmail
        {
            Id = ids.NewId(),
            OrgId = orgId,
            Kind = email.Kind,
            ToAddress = toAddress,
            Subject = email.Subject,
            TextBody = email.Text,
            HtmlBody = email.Html,
            CreatedAt = now,
            NextAttemptAt = now,
        });
    }
}

public sealed record RenderedEmail(string Kind, string Subject, string Text, string Html);
