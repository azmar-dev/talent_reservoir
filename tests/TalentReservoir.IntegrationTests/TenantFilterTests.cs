using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Common;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Tenancy;
using TalentReservoir.Infrastructure.Time;

namespace TalentReservoir.IntegrationTests;

/// <summary>ADR 0002: the org filter isolates tenants and fails closed, for reads and writes.</summary>
[Collection(PostgresGroup.Name)]
public sealed class TenantFilterTests(PostgresFixture pg) : IAsyncLifetime
{
    private static readonly Guid OrgA = Guid.CreateVersion7();
    private static readonly Guid OrgB = Guid.CreateVersion7();
    private string _cs = "";

    public async Task InitializeAsync()
    {
        _cs = await pg.CreateScratchDatabaseAsync("tenant_" + Guid.NewGuid().ToString("N")[..12]);
        await using var db = Create(null);
        await db.Database.EnsureCreatedAsync();
        await using var a = Create(OrgA);
        a.Widgets.AddRange(new Widget { Id = Guid.CreateVersion7(), Name = "a1" }, new Widget { Id = Guid.CreateVersion7(), Name = "a2" });
        await a.SaveChangesAsync();
        await using var b = Create(OrgB);
        b.Widgets.Add(new Widget { Id = Guid.CreateVersion7(), Name = "b1" });
        await b.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Each_org_sees_only_its_own_rows()
    {
        await using var a = Create(OrgA);
        Assert.Equal(["a1", "a2"], await a.Widgets.OrderBy(w => w.Name).Select(w => w.Name).ToListAsync());
        await using var b = Create(OrgB);
        Assert.Equal(["b1"], await b.Widgets.Select(w => w.Name).ToListAsync());
    }

    [Fact]
    public async Task Lookup_by_id_from_another_org_finds_nothing()
    {
        await using var b = Create(OrgB);
        var bId = await b.Widgets.Select(w => w.Id).SingleAsync();
        await using var a = Create(OrgA);
        Assert.Null(await a.Widgets.SingleOrDefaultAsync(w => w.Id == bId));
    }

    [Fact]
    public async Task Query_without_tenant_fails_closed()
    {
        await using var db = Create(null);
        var ex = await Record.ExceptionAsync(() => db.Widgets.ToListAsync());
        Assert.NotNull(ex);
        Assert.True(Chain(ex).Any(e => e is TenantNotSetException), "Expected TenantNotSetException, got: " + ex);
    }

    [Fact]
    public async Task Write_without_tenant_fails_closed()
    {
        await using var db = Create(null);
        db.Widgets.Add(new Widget { Id = Guid.CreateVersion7(), Name = "x" });
        await Assert.ThrowsAsync<TenantNotSetException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task New_rows_get_the_current_org_and_cannot_target_another()
    {
        await using var a = Create(OrgA);
        var w = new Widget { Id = Guid.CreateVersion7(), Name = "auto" };
        a.Widgets.Add(w);
        await a.SaveChangesAsync();
        Assert.Equal(OrgA, w.OrgId);

        a.Widgets.Add(new Widget { Id = Guid.CreateVersion7(), Name = "foreign", OrgId = OrgB });
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SaveChangesAsync());
    }

    [Fact]
    public async Task OrgId_cannot_be_changed()
    {
        await using var a = Create(OrgA);
        var w = await a.Widgets.FirstAsync();
        w.OrgId = OrgB;
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SaveChangesAsync());
    }

    private TestDbContext Create(Guid? org)
    {
        var tenant = new TenantContext();
        if (org is { } o) tenant.SetTenant(o);
        var options = new DbContextOptionsBuilder<TestDbContext>();
        DatabaseSetup.Configure(options, _cs);
        return new TestDbContext(options.Options, tenant);
    }

    private static IEnumerable<Exception> Chain(Exception? e)
    {
        for (; e is not null; e = e.InnerException) yield return e;
    }

    public sealed class Widget : IOrgScoped
    {
        public Guid Id { get; set; }
        public Guid OrgId { get; set; }
        public required string Name { get; set; }
    }

    private sealed class TestDbContext(DbContextOptions<TestDbContext> options, ITenantContext tenant)
        : AppDbContext(options, tenant, new SystemClock(TimeProvider.System))
    {
        public DbSet<Widget> Widgets => Set<Widget>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Widget>().ToTable("widgets");
            base.OnModelCreating(modelBuilder);
        }
    }
}
