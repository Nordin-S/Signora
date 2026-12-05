using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Media;

public enum RotationStatus
{
    Queued,
    Processing,
    Ready,
    Failed,
}

/// <summary>
/// A rendition turned for a rotated screen (D26, database-schema.md §2.4), made from the rotation-0
/// rendition with checksum <see cref="BaseChecksum"/>, so it survives reprocessing. The rows are also
/// the work queue of <c>ProcessRotations</c> (infrastructure.md §4.2). MIME type and duration are
/// those of the base rendition.
/// </summary>
public sealed class RotatedRendition : Entity, IHasCreatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public required string BaseChecksum { get; set; }

    /// <summary>90, 180 or 270 degrees, clockwise (player-spec.md §7.4).</summary>
    public short Rotation { get; set; }
    public RotationStatus Status { get; set; } = RotationStatus.Queued;

    /// <summary>Set with <see cref="RotationStatus.Processing"/>; an expired claim is requeued.</summary>
    public DateTimeOffset? ClaimedAt { get; set; }

    /// <summary>The fields of the file, set when ready.</summary>
    public string? StorageKey { get; set; }
    public string? ChecksumSha256 { get; set; }
    public long? SizeBytes { get; set; }

    /// <summary>Of the file: a landscape video's 90° rendition is 1080×1920.</summary>
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? FailureCode { get; set; }

    /// <summary>Claims since last queued; the third claim without a result fails it (<c>worker_crashed</c>).</summary>
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

internal sealed class RotatedRenditionConfiguration : IEntityTypeConfiguration<RotatedRendition>
{
    public void Configure(EntityTypeBuilder<RotatedRendition> e)
    {
        e.ToTable("rotated_rendition", t =>
        {
            t.HasCheckConstraint("rotated_rendition_base_checksum_check", "base_checksum ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("rotated_rendition_rotation_check", "rotation IN (90,180,270)");
            t.HasCheckConstraint(
                "rotated_rendition_status_check",
                "status IN ('queued','processing','ready','failed')");
            t.HasCheckConstraint("rotated_rendition_checksum_sha256_check", "checksum_sha256 ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint(
                "rotated_rendition_ready_check",
                "status <> 'ready' OR (storage_key IS NOT NULL AND checksum_sha256 IS NOT NULL AND size_bytes IS NOT NULL)");
        });
        // The SQL default lives only in the database (database-schema.md): re-add it by hand in any migration that alters this column.
        e.Property(r => r.Status)
            .HasConversion<SnakeCaseEnumConverter<RotationStatus>>();
        e.Property(r => r.Attempts).HasDefaultValueSql("0");
        e.HasOne<Organization>().WithMany().HasForeignKey(r => r.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("rotated_rendition_organization_id_fkey");
        // One file per base rendition and angle; queueing is an upsert on this key (§2.6.1).
        e.HasIndex(r => new { r.OrganizationId, r.BaseChecksum, r.Rotation }).IsUnique()
            .HasDatabaseName("rotated_rendition_organization_id_base_checksum_rotation_key");
        // ProcessRotations claims the oldest queued row and requeues expired claims.
        e.HasIndex(r => r.CreatedAt).HasFilter("status IN ('queued','processing')")
            .HasDatabaseName("rotated_rendition_queued_idx");
        // Presigned URLs are requested per checksum (D20).
        e.HasIndex(r => r.ChecksumSha256).HasDatabaseName("rotated_rendition_checksum_idx");
    }
}
