using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Core.Data;
using Signora.Testing;

namespace Signora.Core.Tests.Database;

/// <summary>
/// <see cref="SerializableTransaction"/>: a serialization failure repeats the whole body, reads and
/// checks included, in a new transaction (database-schema.md §2.6.1).
/// </summary>
public sealed class SerializableTransactionTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Both runs read the name before either writes, so the second write conflicts; its retry must read the first's result.</summary>
    [Fact]
    public async Task A_conflicting_run_starts_over_from_its_reads()
    {
        var tenant = await postgres.TenantAsync();
        var id = tenant.Organization.Id;
        var read = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        var runs = new int[2];

        async Task RunAsync(int i)
        {
            await using var db = postgres.CreateContext(id);
            await SerializableTransaction.RunAsync(
                db,
                async ct =>
                {
                    var organization = await db.Organizations.SingleAsync(o => o.Id == id, ct);
                    if (++runs[i] == 1)
                    {
                        read[i].SetResult();
                        await read[1 - i].Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                    }

                    organization.Name += "x";
                    await db.SaveChangesAsync(ct);
                    return 0;
                },
                Ct);
        }

        await Task.WhenAll(RunAsync(0), RunAsync(1));

        await using var check = postgres.CreateContext(id);
        Assert.Equal(tenant.Organization.Name + "xx", (await check.Organizations.SingleAsync(o => o.Id == id, Ct)).Name);
        Assert.Equal(3, runs.Sum());
    }

    [Theory]
    [InlineData(PostgresErrorCodes.SerializationFailure)]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    public async Task A_serialization_failure_or_deadlock_runs_the_body_again_with_nothing_tracked(string sqlState)
    {
        await using var db = postgres.CreateContext();
        var runs = 0;

        var result = await SerializableTransaction.RunAsync(
            db,
            _ =>
            {
                Assert.Empty(db.ChangeTracker.Entries());
                db.Users.Add(new Signora.Core.Organizations.AppUser { Email = Seed.UniqueEmail() });
                return ++runs == 1 ? throw Failure(sqlState) : Task.FromResult(runs);
            },
            Ct);

        Assert.Equal(2, result);
    }

    [Fact]
    public async Task The_failure_may_come_wrapped_as_it_does_from_a_save()
    {
        await using var db = postgres.CreateContext();
        var runs = 0;

        await SerializableTransaction.RunAsync(
            db,
            _ => ++runs == 1 ? throw new DbUpdateException("save", Failure(PostgresErrorCodes.SerializationFailure)) : Task.FromResult(0),
            Ct);

        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task Other_errors_are_not_repeated()
    {
        await using var db = postgres.CreateContext();
        var runs = 0;

        await Assert.ThrowsAsync<PostgresException>(() => SerializableTransaction.RunAsync<int>(
            db,
            _ =>
            {
                runs++;
                throw Failure(PostgresErrorCodes.UniqueViolation);
            },
            Ct));

        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task It_gives_up_after_the_attempts_and_throws_the_last_failure()
    {
        await using var db = postgres.CreateContext();
        var runs = 0;

        var error = await Assert.ThrowsAsync<PostgresException>(() => SerializableTransaction.RunAsync<int>(
            db,
            _ =>
            {
                runs++;
                throw Failure(PostgresErrorCodes.SerializationFailure);
            },
            Ct,
            attempts: 3));

        Assert.Equal(PostgresErrorCodes.SerializationFailure, error.SqlState);
        Assert.Equal(3, runs);
    }

    [Fact]
    public async Task A_body_that_returns_commits_and_one_that_throws_rolls_back()
    {
        var tenant = await postgres.TenantAsync();
        var id = tenant.Organization.Id;
        await using var db = postgres.CreateContext(id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => SerializableTransaction.RunAsync<int>(
            db,
            async ct =>
            {
                (await db.Organizations.SingleAsync(o => o.Id == id, ct)).Name = "rolled back";
                await db.SaveChangesAsync(ct);
                throw new InvalidOperationException("no");
            },
            Ct));
        await SerializableTransaction.RunAsync(
            db,
            async ct =>
            {
                (await db.Organizations.SingleAsync(o => o.Id == id, ct)).Name = "kept";
                await db.SaveChangesAsync(ct);
                return 0;
            },
            Ct);

        await using var check = postgres.CreateContext(id);
        Assert.Equal("kept", (await check.Organizations.SingleAsync(o => o.Id == id, Ct)).Name);
    }

    [Fact]
    public async Task A_named_unique_violation_is_retried_only_when_the_caller_asks_and_only_that_constraint()
    {
        await using var db = postgres.CreateContext();
        var runs = 0;
        var collision = new PostgresException("dup", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: "k1");

        await SerializableTransaction.RunAsync(
            db,
            _ => ++runs == 1 ? throw new DbUpdateException("save", collision) : Task.FromResult(0),
            Ct,
            alsoRetry: e => SerializableTransaction.IsUniqueViolationOn(e, "k1"));

        Assert.Equal(2, runs);
        Assert.True(SerializableTransaction.IsUniqueViolationOn(collision, "k1"));
        Assert.False(SerializableTransaction.IsUniqueViolationOn(collision, "other"));
        Assert.False(SerializableTransaction.IsUniqueViolationOn(Failure(PostgresErrorCodes.SerializationFailure), "k1"));
        await Assert.ThrowsAsync<PostgresException>(() => SerializableTransaction.RunAsync<int>(db, _ => throw collision, Ct));
    }

    private static PostgresException Failure(string sqlState) =>
        new("failed", "ERROR", "ERROR", sqlState);
}
