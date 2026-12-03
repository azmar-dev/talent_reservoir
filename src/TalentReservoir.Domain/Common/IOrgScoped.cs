namespace TalentReservoir.Domain.Common;

/// <summary>
/// Marks a business entity that belongs to one organization. Every such entity gets the tenant
/// query filter and has its <see cref="OrgId"/> enforced on save (ADR 0002).
/// </summary>
public interface IOrgScoped
{
    Guid OrgId { get; set; }
}
