using Hangfire;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Hangfire.States;
using Npgsql;
using Signora.Core.Media;
using Signora.Testing;

namespace Signora.Core.Tests.Media;

/// <summary>
/// Real Hangfire storage for jobs that enqueue jobs, in a schema of its own (created by
/// signora_owner), so tests see only their own jobs. No server runs: enqueued jobs stay enqueued.
/// </summary>
internal sealed class TestJobs
{
    private TestJobs(PostgreSqlStorage storage)
    {
        Storage = storage;
        Client = new BackgroundJobClient(storage);
    }

    public PostgreSqlStorage Storage { get; }

    public BackgroundJobClient Client { get; }

    /// <summary>In <paramref name="database"/> (default: the shared one).</summary>
    public static TestJobs Create(PostgresFixture postgres, string? database = null)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(postgres.OwnerConnectionString);
        if (database is not null)
        {
            connectionString.Database = new NpgsqlConnectionStringBuilder(database).Database;
        }

        var options = new PostgreSqlStorageOptions
        {
            SchemaName = "hangfire_test_" + Guid.CreateVersion7().ToString("N"),
            PrepareSchemaIfNecessary = true,
        };
        return new TestJobs(new PostgreSqlStorage(new NpgsqlConnectionFactory(connectionString.ConnectionString, options), options));
    }

    /// <summary>The ids of the <see cref="ProcessRotations"/> jobs in <paramref name="state"/> (default: enqueued).</summary>
    public List<string> Rotations(string? state = null)
    {
        // The queue keeps a job until a worker fetches it, and Start only changes its state, so the
        // state comes from the job itself.
        state ??= EnqueuedState.StateName;
        using var connection = Storage.GetConnection();
        return [.. Storage.GetMonitoringApi().EnqueuedJobs("media", 0, 1000)
            .Where(j => j.Value.Job?.Type == typeof(ProcessRotations) && connection.GetJobData(j.Key)?.State == state)
            .Select(j => j.Key)];
    }

    /// <summary>A worker fetched <paramref name="jobId"/>: it is processing now.</summary>
    public void Start(string jobId) =>
        Assert.True(Client.ChangeState(jobId, new Fetched(), EnqueuedState.StateName));

    /// <summary>The job finished.</summary>
    public void Finish(string jobId) =>
        Assert.True(Client.ChangeState(jobId, new SucceededState(null, 0, 0), ProcessingState.StateName));

    /// <summary>The state a worker sets when it starts a job (Hangfire's <see cref="ProcessingState"/> cannot be built outside it).</summary>
    private sealed class Fetched : IState
    {
        public string Name => ProcessingState.StateName;

        public string? Reason => null;

        public bool IsFinal => false;

        public bool IgnoreJobLoadException => false;

        public Dictionary<string, string> SerializeData() => new()
        {
            ["StartedAt"] = Hangfire.Common.JobHelper.SerializeDateTime(DateTime.UtcNow),
            ["ServerId"] = "test-server",
            ["WorkerId"] = "test-worker",
        };
    }
}
