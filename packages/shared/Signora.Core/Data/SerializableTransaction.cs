using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Signora.Core.Data;

/// <summary>
/// Runs a unit of work in one <c>SERIALIZABLE</c> transaction and runs it again, whole, when
/// PostgreSQL aborts it for a serialization failure (40001) or a deadlock (40P01): the deploy
/// transaction and the pending-assignment resolver (database-schema.md §2.6.1). A conflict means
/// something changed under the work, so the retry starts from the reads, never from the write.
/// </summary>
public static class SerializableTransaction
{
    public const int DefaultAttempts = 5;

    /// <param name="body">
    /// Everything the transaction does, checks included, and must be safe to run again: it gets a
    /// context with nothing tracked and, on a retry, a new transaction. It saves its own changes; the
    /// transaction commits after it returns, so a body that wants nothing written returns early with
    /// nothing saved.
    /// </param>
    public static async Task<T> RunAsync<T>(
        SignoraDbContext db,
        Func<CancellationToken, Task<T>> body,
        CancellationToken ct,
        int attempts = DefaultAttempts,
        Func<Exception, bool>? alsoRetry = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var result = await body(ct);
                await transaction.CommitAsync(ct);
                return result;
            }
            catch (Exception e) when (attempt < attempts && (IsConflict(e) || alsoRetry?.Invoke(e) == true))
            {
                // A short, uneven pause so the writers that collided do not collide again.
                await Task.Delay(Random.Shared.Next(5, 25 * attempt), ct);
            }
        }
    }

    /// <summary>
    /// True for a unique violation (23505) of the constraint <paramref name="constraint"/>, however
    /// wrapped: for a caller whose conflict PostgreSQL may report that way instead of as 40001.
    /// </summary>
    public static bool IsUniqueViolationOn(Exception exception, string constraint)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg && pg.ConstraintName == constraint)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsConflict(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
            {
                return true;
            }
        }

        return false;
    }
}
