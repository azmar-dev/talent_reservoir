using Npgsql;

namespace TalentReservoir.IntegrationTests;

/// <summary>Review L2: the app role can append to audit_log but never change or remove rows.</summary>
[Collection(PostgresGroup.Name)]
public sealed class AuditLogPermissionTests(PostgresFixture pg)
{
    [Theory]
    [InlineData("UPDATE audit_log SET action = 'x'")]
    [InlineData("DELETE FROM audit_log")]
    [InlineData("TRUNCATE audit_log")]
    public async Task App_role_cannot_modify_audit_rows(string sql)
    {
        await using var conn = new NpgsqlConnection(pg.AppConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var e = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState);
    }

    [Theory]
    [InlineData("UPDATE audit_log SET action = 'x'")]
    [InlineData("DELETE FROM audit_log")]
    [InlineData("TRUNCATE audit_log")]
    public async Task Even_the_owner_role_is_stopped_by_the_trigger(string sql)
    {
        await using var conn = new NpgsqlConnection(pg.OwnerConnectionString);
        await conn.OpenAsync();
        await using (var seed = new NpgsqlCommand("INSERT INTO audit_log (id, action, at) VALUES (gen_random_uuid(), 'test.owner', now())", conn))
            await seed.ExecuteNonQueryAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var e = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState);
    }

    [Fact]
    public async Task App_role_can_insert_and_read_audit_rows()
    {
        await using var conn = new NpgsqlConnection(pg.AppConnectionString);
        await conn.OpenAsync();
        await using var insert = new NpgsqlCommand("INSERT INTO audit_log (id, action, at) VALUES (gen_random_uuid(), 'test.append', now())", conn);
        Assert.Equal(1, await insert.ExecuteNonQueryAsync());
        await using var select = new NpgsqlCommand("SELECT count(*) FROM audit_log WHERE action = 'test.append'", conn);
        Assert.True((long)(await select.ExecuteScalarAsync())! >= 1);
    }
}
