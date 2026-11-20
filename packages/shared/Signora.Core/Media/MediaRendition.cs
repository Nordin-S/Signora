using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Media;

/// <summary>The normalized output a device plays: 1080p H.264 or a resized image (infrastructure.md §4.1).</summary>
[SuppressMessage("Naming", "CA1707", Justification = "The underscores give the stored snake_case names.")]
public enum RenditionProfile
{
    H264_1080p30,
    Image_1080p,
}

/// <summary>
/// A rotation-0 rendition of an asset, one per profile (database-schema.md §2.4). The object key
/// is content-addressed within the organization, so identical uploads share the file.
/// </summary>
public sealed class MediaRendition : Entity, IHasCreatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid MediaAssetId { get; set; }
    public RenditionProfile Profile { get; set; }

    /// <summary><c>renditions/{org}/{checksum}.{ext}</c>.</summary>
    public required string StorageKey { get; set; }
    public required string ChecksumSha256 { get; set; }
    public long SizeBytes { get; set; }
    public required string MimeType { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int? DurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class MediaRenditionConfiguration : IEntityTypeConfiguration<MediaRendition>
{
    public void Configure(EntityTypeBuilder<MediaRendition> e)
    {
        e.ToTable("media_rendition", t =>
        {
            t.HasCheckConstraint("media_rendition_profile_check", "profile IN ('h264_1080p30','image_1080p')");
            t.HasCheckConstraint("media_rendition_checksum_sha256_check", "checksum_sha256 ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint(
                "media_rendition_mime_type_check",
                "mime_type IN ('image/jpeg','image/png','video/mp4')");
        });
        e.Property(r => r.Profile).HasConversion<SnakeCaseEnumConverter<RenditionProfile>>();
        e.HasOne<Organization>().WithMany().HasForeignKey(r => r.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("media_rendition_organization_id_fkey");
        // Purging a soft-deleted asset hard-deletes its row; the renditions go with it (§4.3).
        e.HasOne<MediaAsset>().WithMany().HasForeignKey(r => r.MediaAssetId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("media_rendition_media_asset_id_fkey");
        // Reprocessing replaces the rendition of a profile.
        e.HasIndex(r => new { r.MediaAssetId, r.Profile }).IsUnique()
            .HasDatabaseName("media_rendition_media_asset_id_profile_key");
        // Presigned URLs are requested per checksum (D20), and purging checks for shared files (§4.3).
        e.HasIndex(r => r.ChecksumSha256).HasDatabaseName("media_rendition_checksum_idx");
    }
}
