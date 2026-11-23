using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Testing;

namespace Signora.Core.Tests.CrossTenant;

/// <summary>
/// The <c>PartitionMaintenance</c> job and the <c>playback_event</c> table it keeps (database-schema.md §2.7 and §4.1),
/// run as the worker runs it, as <c>signora_app</c>. Each test has a database of its own: the job drops partitions.
/// </summary>
public sealed class PartitionMaintenanceTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 3, 20, 0, TimeSpan.Zero);

    private string _database = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await postgres.CreateDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task The_migration_creates_the_default_partition_and_the_current_and_next_month()
    {
        var created = DateTimeOffset.UtcNow;
        var expected = new[] { "playback_event_default", $"playback_event_{created:yyyy_MM}", $"playback_event_{created.AddMonths(1):yyyy_MM}" };

        Assert.Superset(expected.ToHashSet(), (await PartitionsAsync()).ToHashSet());
        Assert.Equal(
            ["playback_event_ad_time_idx", "playback_event_device_time_idx", "playback_event_pkey"],
            await ScalarsAsync("SELECT indexname FROM pg_indexes WHERE tablename = 'playback_event' ORDER BY 1"));
    }

    [Fact]
    public async Task It_creates_this_month_and_the_next_two_and_a_second_run_changes_nothing()
    {
        var first = await RunAsync(Now);
        var second = await RunAsync(Now);

        var partitions = await PartitionsAsync();
        Assert.Contains("playback_event_2026_11", partitions);
        Assert.Contains("playback_event_2026_12", partitions);
        Assert.Contains("playback_event_2027_01", partitions);
        Assert.DoesNotContain("playback_event_2027_02", partitions);
        Assert.Equal(new MaintenanceResult(0, 0, 0), second);
        Assert.True(first.Created <= 3);
    }

    [Fact]
    public async Task It_drops_the_partitions_that_end_13_months_ago_or_earlier_and_keeps_the_rest()
    {
        // Now is 2026-11-23, so the cutoff is 2025-10-23: a partition ending by then goes, October 2025 (ending 2025-11-01) stays.
        await AddPartitionAsync("2025_09", "2025-09-01", "2025-10-01");
        await AddPartitionAsync("2025_10", "2025-10-01", "2025-11-01");
        await InsertAsync(Guid.CreateVersion7(), new DateTimeOffset(2025, 9, 10, 0, 0, 0, TimeSpan.Zero), Now);
        await InsertAsync(Guid.CreateVersion7(), new DateTimeOffset(2025, 10, 10, 0, 0, 0, TimeSpan.Zero), Now);

        var result = await RunAsync(Now);

        var partitions = await PartitionsAsync();
        Assert.DoesNotContain("playback_event_2025_09", partitions);
        Assert.Contains("playback_event_2025_10", partitions);
        Assert.Equal(1, result.Dropped);
        Assert.Equal(1L, await CountAsync("playback_event"));
        Assert.Equal(0, (await RunAsync(Now)).Dropped);
    }

    [Fact]
    public async Task It_deletes_default_partition_rows_received_over_13_months_ago_and_keeps_recent_outliers()
    {
        // Outliers of an unsynced clock land in the default partition; they are aged by received_at, not started_at.
        var old = Guid.CreateVersion7();
        var recent = Guid.CreateVersion7();
        await InsertAsync(old, new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero), Now.AddMonths(-14));
        await InsertAsync(recent, new DateTimeOffset(1970, 1, 2, 0, 0, 0, TimeSpan.Zero), Now.AddDays(-1));

        var result = await RunAsync(Now);

        Assert.Equal(1L, result.Deleted);
        Assert.Equal([recent], await ScalarsAsync<Guid>("SELECT id FROM playback_event_default"));
    }

    [Fact]
    public async Task A_default_partition_row_inside_a_new_partitions_range_moves_into_it()
    {
        // A device whose clock was ahead stored an event in January 2027; the partition for that month is created
        // later and must take the row, not fail because the default partition holds it.
        var early = Guid.CreateVersion7();
        await InsertAsync(early, new DateTimeOffset(2027, 1, 14, 0, 0, 0, TimeSpan.Zero), Now);
        Assert.Equal(1L, await CountAsync("playback_event_default"));

        var result = await RunAsync(Now);

        Assert.True(result.Created >= 1);
        Assert.Equal(0L, await CountAsync("playback_event_default"));
        Assert.Equal([early], await ScalarsAsync<Guid>("SELECT id FROM playback_event_2027_01"));
    }

    [Fact]
    public async Task Overlapping_runs_both_succeed_and_leave_one_partition_per_month()
    {
        var runs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync(Now.AddMonths(6))));

        Assert.Equal(1, (await PartitionsAsync()).Count(p => p == "playback_event_2027_05"));
        Assert.Equal(3, runs.Sum(r => r.Created));
    }

    private async Task<MaintenanceResult> RunAsync(DateTimeOffset now)
    {
        await using var db = PostgresFixture.CreateContext(_database, null);
        return await new PartitionMaintenance(db, new FixedTime(now), NullLogger<PartitionMaintenance>.Instance).MaintainAsync(Ct);
    }

    private Task<List<string>> PartitionsAsync() => ScalarsAsync(
        "SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid WHERE i.inhparent = 'playback_event'::regclass ORDER BY 1");

    /// <summary>A partition made by hand, as the job would have made it in an earlier month (signora_owner owns the table).</summary>
    private async Task AddPartitionAsync(string suffix, string from, string to)
    {
        var owner = new NpgsqlConnectionStringBuilder(postgres.OwnerConnectionString) { Database = new NpgsqlConnectionStringBuilder(_database).Database };
        await using var connection = new NpgsqlConnection(owner.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"CREATE TABLE playback_event_{suffix} PARTITION OF playback_event FOR VALUES FROM ('{from}+00') TO ('{to}+00')", connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task InsertAsync(Guid id, DateTimeOffset startedAt, DateTimeOffset receivedAt)
    {
        await using var connection = new NpgsqlConnection(_database);
        await connection.OpenAsync(Ct);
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
        await using var connection = new NpgsqlConnection(_database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        var values = new List<T>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetFieldValue<T>(0));
        }

        return values;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
