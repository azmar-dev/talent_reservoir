using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Tenancy;
using TalentReservoir.Infrastructure.Time;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// One Postgres 17 container per test run, initialised like production: the image's bootstrap superuser runs
/// deploy/postgres-init/sql/owner-role.sql (a NOSUPERUSER schema owner) and app-role.sql, then EF migrations are
/// applied as the owner, so a migration that needs superuser rights fails here too.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string AppPassword = "app-test-password";
    public const string OwnerPassword = "owner-test-password";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17.12")
        .WithDatabase("talent_reservoir")
        .WithUsername("talent_reservoir_bootstrap")
        .WithPassword("bootstrap-test-password")
        .Build();

    private string BootstrapConnectionString => _container.GetConnectionString();

    public string OwnerConnectionString => new NpgsqlConnectionStringBuilder(BootstrapConnectionString)
    {
        Username = "talent_reservoir_owner",
        Password = OwnerPassword,
    }.ConnectionString;

    public string AppConnectionString => new NpgsqlConnectionStringBuilder(BootstrapConnectionString)
    {
        Username = "talent_reservoir_app",
        Password = AppPassword,
    }.ConnectionString;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        foreach (var (file, variable, value) in new[] { ("owner-role.sql", "owner_password", OwnerPassword), ("app-role.sql", "app_password", AppPassword) })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "deploy", "postgres-init", "sql", file));
            await _container.CopyAsync(System.Text.Encoding.UTF8.GetBytes(sql), "/tmp/" + file);
            var result = await _container.ExecAsync(
            [
                "psql", "-v", "ON_ERROR_STOP=1", "-U", "talent_reservoir_bootstrap", "-d", "talent_reservoir",
                "-v", $"{variable}={value}", "-f", "/tmp/" + file,
            ]);
            if (result.ExitCode != 0)
                throw new InvalidOperationException(file + " failed: " + result.Stderr);
        }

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
        await using var conn = new NpgsqlConnection(BootstrapConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\" OWNER talent_reservoir_owner", conn);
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
