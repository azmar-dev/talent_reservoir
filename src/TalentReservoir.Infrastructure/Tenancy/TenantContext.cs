using TalentReservoir.Application.Abstractions;

namespace TalentReservoir.Infrastructure.Tenancy;

/// <summary>Scoped tenant holder (ADR 0002). Fails closed when read before being set.</summary>
public sealed class TenantContext : ITenantContext
{
    private Guid? _orgId;

    public bool IsSet => _orgId.HasValue;

    public Guid OrgId => _orgId ?? throw new TenantNotSetException();

    public void SetTenant(Guid orgId)
    {
        if (orgId == Guid.Empty)
            throw new ArgumentException("Org id must not be empty.", nameof(orgId));
        if (_orgId.HasValue && _orgId.Value != orgId)
            throw new InvalidOperationException("The tenant for this scope is already set to a different org.");
        _orgId = orgId;
    }
}
