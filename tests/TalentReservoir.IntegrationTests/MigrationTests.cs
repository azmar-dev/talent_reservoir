using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace TalentReservoir.IntegrationTests;

[Collection(PostgresGroup.Name)]
public class MigrationTests(PostgresFixture pg)
{
    [Fact]
    public async Task Migrations_apply_cleanly_and_leave_nothing_pending()
    {
        await using var db = PostgresFixture.CreateContext(pg.OwnerConnectionString);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }

    [Theory]
    [InlineData("citext")]
    [InlineData("pg_trgm")]
    [InlineData("pgcrypto")]
    public async Task Required_extensions_are_installed(string extension)
    {
        Assert.Equal(1L, await ScalarAsync(pg.OwnerConnectionString, $"SELECT count(*) FROM pg_extension WHERE extname = '{extension}'"));
    }

    [Fact]
    public async Task App_role_can_read_and_write_tables()
    {
        await using var conn = new NpgsqlConnection(pg.AppConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO service_health (name, status, description, checked_at, reported_by) VALUES ('t-app', 'Healthy', null, now(), 'test') " +
            "ON CONFLICT (name) DO UPDATE SET checked_at = now(); SELECT count(*) FROM service_health WHERE name = 't-app';", conn);
        Assert.Equal(1L, await cmd.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("CREATE TABLE should_fail (id int)")]
    [InlineData("DROP TABLE service_health")]
    [InlineData("ALTER TABLE organizations ADD COLUMN x int")]
    public async Task App_role_cannot_change_the_schema(string ddl)
    {
        await using var conn = new NpgsqlConnection(pg.AppConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(ddl, conn);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Contains(ex.SqlState, new[] { PostgresErrorCodes.InsufficientPrivilege });
    }

    private static async Task<object?> ScalarAsync(string cs, string sql)
    {
        await using var conn = new NpgsqlConnection(cs);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync();
    }
}
