using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Organizations;

/// <summary>The organization's companies (ADR 0026): names for lists, and the public brand a job is shown under.</summary>
public sealed class CompanyDirectory(AppDbContext db, ITenantContext tenant)
{
    public Task<Dictionary<Guid, string>> NamesAsync(CancellationToken ct) =>
        db.Companies.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);

    /// <summary>The brand of a job's owner: its company over the group, or the group's own for a group-wide job.</summary>
    public Task<PublicBrand> BrandAsync(Guid? companyId, CancellationToken ct) => BrandAsync(db, tenant.OrgId, companyId, ct);

    /// <summary>As <see cref="BrandAsync(Guid?, CancellationToken)"/>, for code that holds a context and the job's org.
    /// The company is read through the org query filter, so it is always the current tenant's.</summary>
    public static async Task<PublicBrand> BrandAsync(AppDbContext db, Guid orgId, Guid? companyId, CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().Where(o => o.Id == orgId).Select(o => new { o.Name, o.SettingsJson }).SingleAsync(ct);
        var company = companyId is { } id ? await db.Companies.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct) : null;
        return PublicBrand.Of(OrgSettings.FromJson(org.SettingsJson), org.Name, company);
    }
}
