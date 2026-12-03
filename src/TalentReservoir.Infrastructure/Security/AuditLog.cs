using System.Text.Json;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Security;

/// <summary>
/// Writes audit entries (doc 06 §7). <see cref="Record"/> adds to the current unit of work so the entry
/// commits with the change it describes; <see cref="RecordNowAsync"/> commits at once (e.g. failed logins).
/// Never put passwords, codes, tokens or CV text in details.
/// </summary>
public sealed class AuditLog(AppDbContext db, ICurrentRequest request, IClock clock, IIdGenerator ids)
{
    public void Record(string action, string? entityType = null, string? entityId = null, object? details = null,
        Guid? userId = null, Guid? orgId = null)
    {
        db.AuditLog.Add(new AuditEntry
        {
            Id = ids.NewId(),
            OrgId = orgId ?? request.OrgId,
            UserId = userId ?? request.UserId,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Ip = request.Ip,
            At = clock.UtcNow,
            DetailsJson = details is null ? null : JsonSerializer.Serialize(details),
        });
    }

    public async Task RecordNowAsync(string action, string? entityType = null, string? entityId = null, object? details = null,
        Guid? userId = null, Guid? orgId = null, CancellationToken ct = default)
    {
        Record(action, entityType, entityId, details, userId, orgId);
        await db.SaveChangesAsync(ct);
    }
}
