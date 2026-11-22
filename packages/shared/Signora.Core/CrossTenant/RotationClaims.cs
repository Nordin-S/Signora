using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Media;

namespace Signora.Core.CrossTenant;

/// <summary>
/// The scans of <c>ProcessRotations</c> over every organization's <c>rotated_rendition</c> queue
/// (infrastructure.md §4.2). The work on a claimed row then runs under that row's tenant.
/// </summary>
public static class RotationClaims
{
    /// <summary>A third claim that does not finish fails the row (<c>worker_crashed</c>).</summary>
    public const int MaxClaims = 3;

    /// <summary>
    /// Beyond the render's timeout, a live claim may take 5 minutes plus the storage retries of its
    /// download and its upload (<see cref="MediaJob.DefaultRetryDelays"/> each).
    /// </summary>
    public static readonly TimeSpan ExpiryMargin =
        TimeSpan.FromMinutes(5) + (2 * MediaJob.DefaultRetryDelays.Aggregate(TimeSpan.Zero, (sum, d) => sum + d));

    /// <summary>
    /// <c>processing</c> rows whose claim is older than their timeout plus <see cref="ExpiryMargin"/>
    /// (a dead worker) go back to <c>queued</c>, or fail as <c>worker_crashed</c> after their third
    /// claim. The timeout is the render's (<see cref="MediaCommands"/>): 4× the base rendition's
    /// duration plus 10 minutes for video, 2 minutes for an image (or a base rendition that is gone,
    /// which fails at once).
    /// </summary>
    public static Task<int> RequeueExpiredAsync(SignoraDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - ExpiryMargin;
        return db.Database.ExecuteSqlAsync(
            $"""
            UPDATE rotated_rendition r SET
              status = CASE WHEN r.attempts >= {MaxClaims} THEN 'failed' ELSE 'queued' END,
              failure_code = CASE WHEN r.attempts >= {MaxClaims} THEN {MediaFailures.WorkerCrashed} END,
              completed_at = CASE WHEN r.attempts >= {MaxClaims} THEN {now} END,
              claimed_at = NULL
            WHERE r.status = 'processing'
              AND r.claimed_at < {cutoff} - COALESCE(
                (SELECT 4 * max(m.duration_ms) * interval '1 millisecond' + interval '10 minutes'
                 FROM media_rendition m
                 WHERE m.organization_id = r.organization_id AND m.checksum_sha256 = r.base_checksum
                   AND m.duration_ms IS NOT NULL),
                interval '2 minutes')
            """,
            ct);
    }

    /// <summary>
    /// Claims the oldest <c>queued</c> row of any organization in a short transaction: <c>FOR UPDATE
    /// SKIP LOCKED</c>, then <c>processing</c>, <c>claimed_at</c> and one more attempt. Null when
    /// nothing is queued. The claim time is read once the row is locked.
    /// </summary>
    public static async Task<RotatedRendition?> ClaimNextAsync(SignoraDbContext db, TimeProvider time, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ids = await db.Database
            .SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM rotated_rendition
                WHERE status = 'queued'
                ORDER BY created_at, id
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);
        if (ids is not [var id])
        {
            return null;
        }

        var now = time.GetUtcNow();
        await db.RotatedRenditions.IgnoreQueryFilters()
            .Where(r => r.Id == id)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.Status, RotationStatus.Processing)
                    .SetProperty(r => r.ClaimedAt, now)
                    .SetProperty(r => r.Attempts, r => r.Attempts + 1),
                ct);
        var claimed = await db.RotatedRenditions.IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.Id == id, ct);
        await transaction.CommitAsync(ct);
        return claimed;
    }

    /// <summary>Whether any organization has a <c>queued</c> row left, so the job runs again.</summary>
    public static Task<bool> AnyQueuedAsync(SignoraDbContext db, CancellationToken ct) =>
        db.RotatedRenditions.IgnoreQueryFilters().AnyAsync(r => r.Status == RotationStatus.Queued, ct);
}
