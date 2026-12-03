using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Tenancy;
using TalentReservoir.Infrastructure.Time;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// One Postgres 17 container per test run, initialised like production: the owner role from the image,
/// the app role from deploy/postgres-init/sql/app-role.sql, then EF migrations applied as owner.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string AppPassword = "app-test-password";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17.12")
        .WithDatabase("talent_reservoir")
        .WithUsername("talent_reservoir_owner")
        .WithPassword("owner-test-password")
        .Build();

    public string OwnerConnectionString => _container.GetConnectionString();

    public string AppConnectionString => new NpgsqlConnectionStringBuilder(OwnerConnectionString)
    {
        Username = "talent_reservoir_app",
        Password = AppPassword,
    }.ConnectionString;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        var sql = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "deploy", "postgres-init", "sql", "app-role.sql"));
        await _container.CopyAsync(System.Text.Encoding.UTF8.GetBytes(sql), "/tmp/app-role.sql");
        var result = await _container.ExecAsync(
        [
            "psql", "-v", "ON_ERROR_STOP=1", "-U", "talent_reservoir_owner", "-d", "talent_reservoir",
            "-v", $"app_password={AppPassword}", "-f", "/tmp/app-role.sql",
        ]);
        if (result.ExitCode != 0)
            throw new InvalidOperationException("app-role.sql failed: " + result.Stderr);

        await using var db = CreateContext(OwnerConnectionString);
        await db.Database.MigrateAsync();
    }

    public static AppDbContext CreateContext(string connectionString, TenantContext? tenant = null)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();
        DatabaseSetup.Configure(options, connectionString);
        return new AppDbContext(options.Options, tenant ?? new TenantContext(), new SystemClock(TimeProvider.System));
    }

    public async Task<string> CreateScratchDatabaseAsync(string name)
    {
        await using var conn = new NpgsqlConnection(OwnerConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", conn);
        await cmd.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(OwnerConnectionString) { Database = name }.ConnectionString;
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TalentReservoir.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root not found.");
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresGroup : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
