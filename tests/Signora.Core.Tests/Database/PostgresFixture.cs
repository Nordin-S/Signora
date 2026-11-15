using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Core.Data;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Signora.Core.Tests.Database.PostgresFixture))]

namespace Signora.Core.Tests.Database;

/// <summary>
/// One PostgreSQL 18 container per test run, set up like production: the init script creates
/// signora_owner and signora_app, the migrations run as signora_owner, and tests connect as
/// signora_app unless they say otherwise.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    /// <summary>Keep in step with docker-compose.dev.yml.</summary>
    private const string Image = "postgres:18.7@sha256:2ea8630df176ad090ec92136dee850397c5af8781e4bcf2e4162593691c61bbc";
    private const string OwnerPassword = "owner-test";
    private const string AppPassword = "app-test";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image)
        .WithDatabase("postgres")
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
        await using var db = CreateContext(OwnerConnectionString);
        await db.Database.MigrateAsync();
    }

    public ValueTask DisposeAsync() => _container.DisposeAsync();

    public SignoraDbContext CreateContext(TimeProvider? time = null) => CreateContext(AppConnectionString, time);

    public static SignoraDbContext CreateContext(string connectionString, TimeProvider? time = null)
    {
        var options = new DbContextOptionsBuilder<SignoraDbContext>();
        DatabaseSetup.Configure(options, connectionString, new TimestampInterceptor(time ?? TimeProvider.System));
        return new SignoraDbContext(options.Options);
    }

    private string ConnectionString(string user, string password) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = "signora",
            Username = user,
            Password = password,
        }.ConnectionString;
}
