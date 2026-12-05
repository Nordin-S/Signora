using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Signora.Testing;
using Signora.Worker;

namespace Signora.Worker.Tests;

/// <summary>#225: the liveness file is touched only while Hangfire's own server heartbeat is fresh.</summary>
public sealed class WorkerLivenessTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "worker-alive-" + Guid.NewGuid().ToString("N"));
    private string _connectionString = "";
    private PostgreSqlStorage _storage = null!;
    private BackgroundJobServer? _media;
    private BackgroundJobServer? _maintenance;

    public async ValueTask InitializeAsync()
    {
        // Own database: another test class's servers must not satisfy the check.
        _connectionString = await postgres.CreateDatabaseAsync();
        // The init script creates this schema in the `signora` database only (infrastructure.md §3).
        var owner = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Username = new NpgsqlConnectionStringBuilder(postgres.OwnerConnectionString).Username,
            Password = new NpgsqlConnectionStringBuilder(postgres.OwnerConnectionString).Password,
        }.ConnectionString;
        await using (var connection = new NpgsqlConnection(owner))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var create = new NpgsqlCommand("CREATE SCHEMA hangfire; GRANT ALL ON SCHEMA hangfire TO signora_app", connection);
            await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        _storage = Storage(_connectionString);
    }

    public ValueTask DisposeAsync()
    {
        _media?.Dispose();
        _maintenance?.Dispose();
        File.Delete(_path);
        return ValueTask.CompletedTask;
    }

    private static PostgreSqlStorage Storage(string connectionString) =>
        new(new Hangfire.PostgreSql.Factories.NpgsqlConnectionFactory(connectionString, new PostgreSqlStorageOptions { SchemaName = "hangfire" }), new PostgreSqlStorageOptions { SchemaName = "hangfire" });

    private void StartServers(bool both = true)
    {
        _media = new BackgroundJobServer(new BackgroundJobServerOptions { ServerName = WorkerLiveness.MediaServerName, Queues = ["media"], WorkerCount = 1 }, _storage);
        if (both)
        {
            _maintenance = new BackgroundJobServer(new BackgroundJobServerOptions { ServerName = WorkerLiveness.MaintenanceServerName, Queues = ["maintenance"], WorkerCount = 1 }, _storage);
        }
    }

    /// <summary>Hangfire registers a server on its own thread, shortly after the constructor returns.</summary>
    private async Task WaitForServersAsync(int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_storage.GetMonitoringApi().Servers().Count(server => server.Name.StartsWith("signora-worker-", StringComparison.Ordinal)) < count)
        {
            Assert.True(DateTime.UtcNow < deadline, "the Hangfire servers did not register");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }

    private WorkerLiveness Liveness(JobStorage? storage = null) =>
        new(storage ?? _storage, TimeProvider.System, _path, NullLogger<WorkerLiveness>.Instance);

    [Fact]
    public async Task Touches_the_file_while_both_servers_beat()
    {
        StartServers();
        await WaitForServersAsync(2);
        Liveness().Tick();
        Assert.True(File.Exists(_path));

        File.SetLastWriteTimeUtc(_path, DateTime.UtcNow.AddHours(-1));
        Liveness().Tick();
        Assert.True(DateTime.UtcNow - File.GetLastWriteTimeUtc(_path) < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Leaves_the_file_alone_when_a_heartbeat_is_stale()
    {
        StartServers();
        await WaitForServersAsync(2);
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("UPDATE hangfire.server SET lastheartbeat = now() - interval '10 minutes' WHERE id LIKE '%-media:%'", connection);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        }

        File.WriteAllBytes(_path, []);
        var old = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(_path, old);
        Liveness().Tick();
        Assert.Equal(old, File.GetLastWriteTimeUtc(_path));
    }

    [Fact]
    public async Task Does_not_create_the_file_when_a_server_is_missing()
    {
        StartServers(both: false);
        await WaitForServersAsync(1);
        Liveness().Tick();
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public async Task Does_not_create_the_file_when_the_lookup_fails()
    {
        StartServers();
        await WaitForServersAsync(2);
        var unreachable = Storage("Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=1;Command Timeout=1");
        Liveness(unreachable).Tick();
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public async Task Stops_when_the_host_stops()
    {
        StartServers();
        await WaitForServersAsync(2);
        using var liveness = Liveness();
        await liveness.StartAsync(TestContext.Current.CancellationToken);
        await liveness.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(liveness.ExecuteTask is { IsCompleted: true });
    }
}
