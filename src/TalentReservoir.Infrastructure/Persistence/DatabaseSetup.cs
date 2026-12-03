using Microsoft.EntityFrameworkCore;

namespace TalentReservoir.Infrastructure.Persistence;

public static class DatabaseSetup
{
    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options
            .UseNpgsql(WithoutGss(connectionString), npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention();

    /// <summary>
    /// No Kerberos/GSS: the database is on the internal Docker network with password auth. Npgsql would
    /// otherwise probe for libgssapi on every start and print a load error in containers without it.
    /// </summary>
    public static string WithoutGss(string connectionString) =>
        new Npgsql.NpgsqlConnectionStringBuilder(connectionString) { GssEncryptionMode = Npgsql.GssEncryptionMode.Disable }.ConnectionString;
}
