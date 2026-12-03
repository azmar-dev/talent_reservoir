using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Identity;

/// <summary>
/// The only way admin features read users: always filtered by the current tenant (ADR 0006), since the
/// Identity tables have no automatic query filter.
/// </summary>
public sealed class UserDirectory(AppDbContext db, ITenantContext tenant, UserManager<AppUser> users)
{
    public IQueryable<AppUser> Users => db.Users.Where(u => u.OrgId == tenant.OrgId);

    public Task<AppUser?> FindAsync(Guid id, CancellationToken ct = default) =>
        Users.SingleOrDefaultAsync(u => u.Id == id, ct);

    public async Task<string?> RoleOfAsync(AppUser user) => (await users.GetRolesAsync(user)).FirstOrDefault();

    public async Task<Dictionary<Guid, string>> RolesByUserAsync(CancellationToken ct = default)
    {
        var orgId = tenant.OrgId;
        return await (from ur in db.UserRoles
                      join r in db.Roles on ur.RoleId equals r.Id
                      join u in db.Users on ur.UserId equals u.Id
                      where u.OrgId == orgId
                      select new { ur.UserId, r.Name })
            .ToDictionaryAsync(x => x.UserId, x => x.Name!, ct);
    }

    public async Task<int> CountActiveAdminsAsync(CancellationToken ct = default)
    {
        var orgId = tenant.OrgId;
        return await (from ur in db.UserRoles
                      join r in db.Roles on ur.RoleId equals r.Id
                      join u in db.Users on ur.UserId equals u.Id
                      where u.OrgId == orgId && u.IsActive && r.Name == Domain.Security.Roles.Admin
                      select u.Id).CountAsync(ct);
    }
}
