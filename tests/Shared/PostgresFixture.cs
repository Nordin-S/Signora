using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Core.Data;
using Signora.Core.Tenancy;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Signora.Testing.PostgresFixture))]

namespace Signora.Testing;

/// <summary>
/// One PostgreSQL 18 container per test assembly, set up like production: the init script creates
/// signora_owner and signora_app, the migrations run as signora_owner, and tests connect as
/// signora_app unless they say otherwise. Shared source: linked into each test project that needs
/// a database (tests/Shared).
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    /// <summary>Keep in step with docker-compose.dev.yml.</summary>
    private const string Image = "postgres:18.7@sha256:2ea8630df176ad090ec92136dee850397c5af8781e4bcf2e4162593691c61bbc";
    private const string OwnerPassword = "owner-test";
    private const string AppPassword = "app-test";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image)
        .WithDatabase("postgres")
        // Every app a test starts keeps an idle Npgsql pool on its database after it is disposed (pools
        // are static), so the suite needs more than the default 100 connections (#260).
        .WithCommand("-c", "max_connections=500")
        .WithResourceMapping(
            new FileInfo(Path.Combine(AppContext.BaseDirectory, "Database", "01-roles.sh")),
            "/docker-entrypoint-initdb.d/")
        .WithResourceMapping(System.Text.Encoding.UTF8.GetBytes(OwnerPassword + "\n"), "/run/secrets/postgres_owner_password")
        .WithResourceMapping(System.Text.Encoding.UTF8.GetBytes(AppPassword + "\n"), "/run/secrets/postgres_app_password")
        .Build();

    public string OwnerConnectionString => ConnectionString("signora_owner", OwnerPassword);
    public string AppConnectionString => ConnectionString("signora_app", AppPassword);

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await using var db = CreateContext(OwnerConnectionString, null);
        await db.Database.MigrateAsync();
    }

    /// <summary>
    /// A new, migrated database in the same container, for a test that needs one nobody else writes
    /// to (first-start behaviour). Returns its signora_app connection string.
    /// </summary>
    public async Task<string> CreateDatabaseAsync()
    {
        var name = "signora_" + Guid.CreateVersion7().ToString("N");
        await using (var superuser = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await superuser.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name} OWNER signora_owner", superuser);
            await create.ExecuteNonQueryAsync();
        }

        var owner = WithDatabase(OwnerConnectionString, name);
        await using (var db = CreateContext(owner, null))
        {
            await db.Database.MigrateAsync();
        }

        // Nobody uses this owner pool again: close its idle connection now instead of after 5 minutes.
        await using (var connection = new NpgsqlConnection(owner))
        {
            NpgsqlConnection.ClearPool(connection);
        }

        return WithDatabase(AppConnectionString, name);
    }

    private static string WithDatabase(string connectionString, string database) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString;

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    /// <summary>A signora_app context acting for <paramref name="organizationId"/> (none: no tenant).</summary>
    public SignoraDbContext CreateContext(Guid? organizationId = null, TimeProvider? time = null, bool isPlatformAdmin = false) =>
        CreateContext(AppConnectionString, organizationId, time, isPlatformAdmin);

    public static SignoraDbContext CreateContext(
        string connectionString,
        Guid? organizationId,
        TimeProvider? time = null,
        bool isPlatformAdmin = false)
    {
        var tenant = new TenantContext();
        if (organizationId is { } id)
        {
            tenant.Set(id, isPlatformAdmin);
        }

        var options = new DbContextOptionsBuilder<SignoraDbContext>();
        DatabaseSetup.Configure(options, connectionString, new TimestampInterceptor(time ?? TimeProvider.System));
        return new SignoraDbContext(options.Options, tenant);
    }

    private string ConnectionString(string user, string password) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = "signora",
            Username = user,
            Password = password,
        }.ConnectionString;
}
