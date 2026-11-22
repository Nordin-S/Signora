using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;

namespace Signora.Core.Media;

/// <summary>
/// Queues rotated renditions (D26, infrastructure.md §4.2). The <c>rotated_rendition</c> rows are the
/// queue, inserted in the caller's transaction, so no request is lost between a commit and an enqueue.
/// </summary>
public static class RotationQueueing
{
    /// <summary>
    /// The rotations other than 0 among the tenant's devices that are not revoked (through the
    /// tenant filter): those an asset needs today.
    /// </summary>
    public static Task<List<short>> RotationsInUseAsync(SignoraDbContext db, CancellationToken ct) =>
        db.Devices
            .Where(d => d.RevokedAt == null && d.Rotation != 0)
            .Select(d => d.Rotation)
            .Distinct()
            .OrderBy(r => r)
            .ToListAsync(ct);

    /// <summary>
    /// The queueing upsert of database-schema.md §2.6.1 for each of <paramref name="rotations"/> of the
    /// rendition <paramref name="baseChecksum"/>: a missing row is inserted <c>queued</c>, a failed one
    /// is queued again from scratch, any other is kept. Returns how many rows it queued.
    /// </summary>
    public static async Task<int> QueueAsync(
        SignoraDbContext db, string baseChecksum, IEnumerable<short> rotations, CancellationToken ct)
    {
        var organizationId = db.Tenant.OrganizationId
            ?? throw new InvalidOperationException("Queueing rotations needs a tenant.");
        var queued = 0;
        foreach (var rotation in rotations)
        {
            queued += await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO rotated_rendition (id, organization_id, base_checksum, rotation)
                VALUES ({Guid.CreateVersion7()}, {organizationId}, {baseChecksum}, {rotation})
                ON CONFLICT (organization_id, base_checksum, rotation) DO UPDATE
                  SET status = 'queued', attempts = 0, failure_code = NULL, claimed_at = NULL, completed_at = NULL
                  WHERE rotated_rendition.status = 'failed'
                """,
                ct);
        }

        return queued;
    }
}
