using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// Named system job (rule 14): the orgs with a "Send test email" waiting. Reads org ids only; each test then runs under
/// its own tenant in <see cref="EmailSettingsTester"/>.
/// </summary>
public sealed class EmailTestDue(AppDbContext db, IClock clock)
{
    public Task<List<Guid>> OrgsAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        return db.EmailSettings.IgnoreQueryFilters()
            .Where(s => s.TestStatus == EmailTestStatus.Pending && (s.TestLeaseUntil == null || s.TestLeaseUntil < now))
            .Select(s => s.OrgId).ToListAsync(ct);
    }
}
