using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Media;

public enum MediaKind
{
    Image,
    Video,
}

/// <summary>Uploading until the browser finishes the PUT, then processed by the worker.</summary>
public enum MediaAssetStatus
{
    Uploading,
    Processing,
    Ready,
    Failed,
}

/// <summary>
/// An uploaded original (database-schema.md §2.4). Devices never receive it, only its renditions.
/// Soft-deleted, because deployments may still reference its renditions (§4.3); the
/// <see cref="SignoraDbContext.SoftDeleteFilter"/> filter hides deleted assets.
/// </summary>
public sealed class MediaAsset : Entity, IHasCreatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public MediaKind Kind { get; set; }

    /// <summary>Editable display name; defaults to the filename.</summary>
    public required string Name { get; set; }
    public required string OriginalFilename { get; set; }
    public required string MimeType { get; set; }
    public long SizeBytes { get; set; }

    /// <summary><c>originals/{org}/{asset_id}</c>.</summary>
    public required string StorageKey { get; set; }

    /// <summary>Of the original; set by the worker.</summary>
    public string? ChecksumSha256 { get; set; }

    /// <summary>Of the original, after EXIF/rotation metadata.</summary>
    public int? Width { get; set; }
    public int? Height { get; set; }

    /// <summary>Video only.</summary>
    public int? DurationMs { get; set; }

    /// <summary>Trimmed ffprobe/vips output as JSON (<c>jsonb</c>), for support.</summary>
    public string? Probe { get; set; }

    /// <summary><c>thumbnails/{org}/{asset_id}.webp</c>.</summary>
    public string? ThumbnailKey { get; set; }
    public MediaAssetStatus Status { get; set; } = MediaAssetStatus.Uploading;
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public Guid? UploadedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }

    /// <summary>PostgreSQL <c>xmin</c>; the management API exposes it as the ETag.</summary>
    public uint Version { get; private set; }
}

internal sealed class MediaAssetConfiguration : IEntityTypeConfiguration<MediaAsset>
{
    public void Configure(EntityTypeBuilder<MediaAsset> e)
    {
        e.ToTable("media_asset", t =>
        {
            t.HasCheckConstraint("media_asset_kind_check", "kind IN ('image','video')");
            t.HasCheckConstraint(
                "media_asset_mime_type_check",
                "mime_type IN ('image/jpeg','image/png','image/webp','video/mp4','video/quicktime')");
            t.HasCheckConstraint("media_asset_size_bytes_check", "size_bytes > 0");
            t.HasCheckConstraint("media_asset_checksum_sha256_check", "checksum_sha256 ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint(
                "media_asset_status_check",
                "status IN ('uploading','processing','ready','failed')");
        });
        e.Property(a => a.Kind).HasConversion<SnakeCaseEnumConverter<MediaKind>>();
        // The SQL default lives only in the database (database-schema.md): re-add it by hand in any migration that alters this column.
        e.Property(a => a.Status)
            .HasConversion<SnakeCaseEnumConverter<MediaAssetStatus>>();
        e.Property(a => a.Probe).HasColumnType("jsonb");
        e.HasOne<Organization>().WithMany().HasForeignKey(a => a.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("media_asset_organization_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(a => a.UploadedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("media_asset_uploaded_by_fkey");
        // The media library lists live assets newest first.
        e.HasIndex(a => new { a.OrganizationId, a.CreatedAt })
            .IsDescending(false, true)
            .HasFilter("deleted_at IS NULL")
            .HasDatabaseName("media_asset_org_created_idx");
        // Lookups by the original's checksum (CLAUDE.md: media checksums are indexed).
        e.HasIndex(a => new { a.OrganizationId, a.ChecksumSha256 }).HasDatabaseName("media_asset_checksum_idx");
        e.HasQueryFilter(SignoraDbContext.SoftDeleteFilter, a => a.DeletedAt == null);
        e.Property(a => a.Version).IsRowVersion();
    }
}
