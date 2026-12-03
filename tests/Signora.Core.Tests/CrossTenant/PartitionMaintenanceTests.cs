using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Testing;

namespace Signora.Core.Tests.CrossTenant;

/// <summary>
/// The <c>PartitionMaintenance</c> job and the <c>playback_event</c> table it keeps (database-schema.md §2.7 and §4.1),
/// run as the worker runs it, as <c>signora_app</c>. The job works from the database clock, so every date here is
/// relative to the real current month. Each test has a database of its own: the job drops partitions.
/// </summary>
public sealed class PartitionMaintenanceTests(PostgresFixture postgres) : IAsyncLifetime
{
    private string _database = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The first instant of the current month (UTC) moved by <paramref name="months"/>.</summary>
    private static DateTimeOffset Month(int months)
    {
        var now = DateTimeOffset.UtcNow;
        return new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(months);
    }

    private static string Name(int months) => $"playback_event_{Month(months):yyyy_MM}";

    // No pooling: a database per test would otherwise leave idle connections behind and exhaust the server's slots.
    public async ValueTask InitializeAsync() => _database = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync()) { Pooling = false }.ConnectionString;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task The_migration_creates_the_default_partition_and_the_current_and_next_month()
    {
        Assert.Equal(
            new[] { "playback_event_default", Name(0), Name(1) }.Order(),
            (await PartitionsAsync()).Order());
        Assert.Equal(
            ["playback_event_ad_time_idx", "playback_event_device_time_idx", "playback_event_pkey"],
            await ScalarsAsync("SELECT indexname FROM pg_indexes WHERE tablename = 'playback_event' ORDER BY 1"));
    }

    [Fact]
    public async Task It_creates_this_month_and_the_next_two_and_a_second_run_changes_nothing()
    {
        var first = await RunAsync();
        var second = await RunAsync();

        var partitions = await PartitionsAsync();
        Assert.Contains(Name(0), partitions);
        Assert.Contains(Name(1), partitions);
        Assert.Contains(Name(2), partitions);
        Assert.DoesNotContain(Name(3), partitions);
        Assert.Equal(1, first.Created);
        Assert.Equal(new MaintenanceResult(0, 0, 0), second);
    }

    [Fact]
    public async Task It_drops_the_partitions_that_end_13_months_ago_or_earlier_and_keeps_the_rest()
    {
        // The cutoff is now minus 13 months, in the middle of month -13: month -14 ended before it, month -13 has not ended.
        await AddPartitionAsync(-14);
        await AddPartitionAsync(-13);
        await InsertAsync(Guid.CreateVersion7(), Month(-14).AddDays(10), DateTimeOffset.UtcNow);
        await InsertAsync(Guid.CreateVersion7(), Month(-13).AddDays(10), DateTimeOffset.UtcNow);

        var result = await RunAsync();

        var partitions = await PartitionsAsync();
        Assert.DoesNotContain(Name(-14), partitions);
        Assert.Contains(Name(-13), partitions);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(1L, await CountAsync("playback_event"));
        Assert.Equal(0, (await RunAsync()).Dropped);
    }

    [Fact]
    public async Task It_deletes_default_partition_rows_received_over_13_months_ago_and_keeps_recent_outliers()
    {
        // Outliers of an unsynced clock land in the default partition; they are aged by received_at, not started_at.
        var old = Guid.CreateVersion7();
        var recent = Guid.CreateVersion7();
        await InsertAsync(old, new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.UtcNow.AddMonths(-14));
        await InsertAsync(recent, new DateTimeOffset(1970, 1, 2, 0, 0, 0, TimeSpan.Zero), DateTimeOffset.UtcNow.AddDays(-1));

        var result = await RunAsync();

        Assert.Equal(1L, result.Deleted);
        Assert.Equal([recent], await ScalarsAsync<Guid>("SELECT id FROM playback_event_default"));
    }

    [Fact]
    public async Task A_default_partition_row_inside_a_new_partitions_range_moves_into_it()
    {
        // A device whose clock ran ahead stored an event two months out; the partition for that month is created
        // later and must take the row, not fail because the default partition holds it.
        var early = Guid.CreateVersion7();
        await InsertAsync(early, Month(2).AddDays(13), DateTimeOffset.UtcNow);
        Assert.Equal(1L, await CountAsync("playback_event_default"));

        var result = await RunAsync();

        Assert.Equal(1, result.Created);
        Assert.Equal(0L, await CountAsync("playback_event_default"));
        Assert.Equal([early], await ScalarsAsync<Guid>($"SELECT id FROM {Name(2)}"));
        Assert.Equal(1L, await CountAsync("playback_event"));
    }

    [Fact]
    public async Task Overlapping_runs_both_succeed_and_leave_one_partition_per_month()
    {
        var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync()));

        Assert.Equal(1, (await PartitionsAsync()).Count(p => p == Name(2)));
        Assert.Equal(1, runs.Sum(r => r.Created));
    }

    [Theory]
    [InlineData(-1, 13)]
    [InlineData(13, 13)]
    [InlineData(2, 12)]
    [InlineData(2, 1)]
    [InlineData(2, 121)]
    public async Task Arguments_outside_what_the_job_passes_are_refused(int ahead, int retention)
    {
        await using var connection = await AppConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT * FROM playback_event_maintain($1, $2)", connection)
        {
            Parameters = { new() { Value = ahead }, new() { Value = retention } },
        };

        await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
    }

    [Fact]
    public async Task The_function_is_not_open_to_everyone_and_objects_the_caller_makes_do_not_take_its_place()
    {
        // signora_app runs the function with the owner's rights, so it must not trust names the caller can shadow:
        // temporary tables named like the ones it uses, and a trigger on one, are never touched.
        await using var connection = await AppConnectionAsync();
        await ExecuteAsync(
            connection,
            $"""
            CREATE TEMP TABLE playback_event_default (LIKE public.playback_event);
            CREATE TEMP TABLE playback_event_moved (LIKE public.playback_event);
            CREATE TEMP TABLE {Name(2)} (LIKE public.playback_event);
            CREATE FUNCTION pg_temp.shadow() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'shadow ran'; END $$;
            CREATE TRIGGER shadow BEFORE INSERT OR DELETE ON pg_temp.playback_event_default FOR EACH ROW EXECUTE FUNCTION pg_temp.shadow();
            """);

        await ExecuteAsync(connection, "SELECT * FROM playback_event_maintain(2, 13)");

        Assert.Contains(Name(2), await PartitionsAsync());
        Assert.Equal(
            1L,
            (long)(await new NpgsqlCommand("SELECT count(*) FROM pg_class WHERE relname = 'playback_event_moved'", connection).ExecuteScalarAsync(Ct))!);
        // The function is the only way in: it is not executable by PUBLIC, only by signora_app.
        Assert.Equal(
            ["signora_app"],
            await ScalarsAsync("SELECT grantee::text FROM information_schema.role_routine_grants WHERE routine_name = 'playback_event_maintain' AND grantee <> 'signora_owner'"));
    }

    private async Task<MaintenanceResult> RunAsync()
    {
        await using var db = PostgresFixture.CreateContext(_database, null);
        return await new PartitionMaintenance(db, NullLogger<PartitionMaintenance>.Instance).MaintainAsync(Ct);
    }

    private async Task<NpgsqlConnection> AppConnectionAsync()
    {
        var connection = new NpgsqlConnection(_database);
        await connection.OpenAsync(Ct);
        return connection;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private Task<List<string>> PartitionsAsync() => ScalarsAsync(
        "SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid WHERE i.inhparent = 'public.playback_event'::regclass ORDER BY 1");

    /// <summary>A partition made by hand, as the job would have made it in an earlier month (signora_owner owns the table).</summary>
    private async Task AddPartitionAsync(int months)
    {
        var owner = new NpgsqlConnectionStringBuilder(postgres.OwnerConnectionString) { Database = new NpgsqlConnectionStringBuilder(_database).Database, Pooling = false };
        await using var connection = new NpgsqlConnection(owner.ConnectionString);
        await connection.OpenAsync(Ct);
        await ExecuteAsync(
            connection,
            $"CREATE TABLE {Name(months)} PARTITION OF playback_event FOR VALUES FROM ('{Month(months):yyyy-MM-dd}+00') TO ('{Month(months + 1):yyyy-MM-dd}+00')");
    }

    private async Task InsertAsync(Guid id, DateTimeOffset startedAt, DateTimeOffset receivedAt)
    {
        await using var connection = await AppConnectionAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO playback_event (id, organization_id, device_id, deployment_id, manifest_hash, item_id, advertisement_id, asset_checksum,
                                        started_at, ended_at, duration_ms, status, clock_synced, received_at)
            VALUES ($1, $2, $2, $2, 'sha256:x', $2, $2, 'sha256:x', $3, $3, 1000, 'completed', false, $4)
            """,
            connection)
        {
            Parameters = { new() { Value = id }, new() { Value = Guid.NewGuid() }, new() { Value = startedAt }, new() { Value = receivedAt } },
        };
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<long> CountAsync(string table) => (await ScalarsAsync<long>($"SELECT count(*) FROM {table}")).Single();

    private Task<List<string>> ScalarsAsync(string sql) => ScalarsAsync<string>(sql);

    private async Task<List<T>> ScalarsAsync<T>(string sql)
    {
        await using var connection = await AppConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var values = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetFieldValue<T>(0));
        }

        return values;
    }
}
