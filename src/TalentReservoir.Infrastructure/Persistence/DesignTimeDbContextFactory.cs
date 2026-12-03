using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TalentReservoir.Infrastructure.Tenancy;
using TalentReservoir.Infrastructure.Time;

namespace TalentReservoir.Infrastructure.Persistence;

/// <summary>Used only by `dotnet ef`. Never connects unless a command needs a database.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("TALENT_RESERVOIR_DB_OWNER")
                 ?? "Host=localhost;Database=talent_reservoir;Username=talent_reservoir_owner";
        var options = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseSetup.Configure(options, cs);
        return new AppDbContext(options.Options, new TenantContext(), new SystemClock(TimeProvider.System));
    }
}
