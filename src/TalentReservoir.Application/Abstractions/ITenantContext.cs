namespace TalentReservoir.Application.Abstractions;

/// <summary>
/// The organization the current unit of work runs for (ADR 0002). Set once per request (API) or per
/// queue item (Worker). Reading <see cref="OrgId"/> before it is set throws: tenant access fails closed.
/// </summary>
public interface ITenantContext
{
    bool IsSet { get; }

    /// <exception cref="TenantNotSetException">No tenant has been set for this scope.</exception>
    Guid OrgId { get; }

    /// <summary>Sets the tenant. Setting a different tenant on an already-set scope throws.</summary>
    void SetTenant(Guid orgId);
}

public sealed class TenantNotSetException()
    : InvalidOperationException("No tenant is set for this scope. Business data cannot be accessed without an org (ADR 0002).");
