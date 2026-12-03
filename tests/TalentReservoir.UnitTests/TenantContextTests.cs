using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Tenancy;

namespace TalentReservoir.UnitTests;

public class TenantContextTests
{
    [Fact]
    public void Reading_before_set_fails_closed()
    {
        var t = new TenantContext();
        Assert.False(t.IsSet);
        Assert.Throws<TenantNotSetException>(() => t.OrgId);
    }

    [Fact]
    public void Set_then_read()
    {
        var t = new TenantContext();
        var org = Guid.CreateVersion7();
        t.SetTenant(org);
        Assert.True(t.IsSet);
        Assert.Equal(org, t.OrgId);
        t.SetTenant(org); // same org again is fine
    }

    [Fact]
    public void Cannot_switch_to_another_org_in_the_same_scope()
    {
        var t = new TenantContext();
        t.SetTenant(Guid.CreateVersion7());
        Assert.Throws<InvalidOperationException>(() => t.SetTenant(Guid.CreateVersion7()));
    }

    [Fact]
    public void Empty_org_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new TenantContext().SetTenant(Guid.Empty));
    }
}
