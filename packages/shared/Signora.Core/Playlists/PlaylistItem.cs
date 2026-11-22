using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Advertisements;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Playlists;

/// <summary>
/// One advertisement in a playlist (database-schema.md §2.5). <see cref="Position"/> is dense from 0;
/// the unique constraint on (playlist, position) is deferred, so a whole list can be rewritten in
/// one transaction.
/// </summary>
public sealed class PlaylistItem : Entity, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid PlaylistId { get; set; }
    public Guid AdvertisementId { get; set; }
    public int Position { get; set; }

    /// <summary>Images only (MVP); the application rejects it on videos.</summary>
    public int? DurationSecondsOverride { get; set; }
}

internal sealed class PlaylistItemConfiguration : IEntityTypeConfiguration<PlaylistItem>
{
    public void Configure(EntityTypeBuilder<PlaylistItem> e)
    {
        e.ToTable("playlist_item", t =>
        {
            t.HasCheckConstraint("playlist_item_position_check", "position >= 0");
            t.HasCheckConstraint(
                "playlist_item_duration_seconds_override_check",
                "duration_seconds_override BETWEEN 1 AND 3600");
        });
        e.HasOne<Organization>().WithMany().HasForeignKey(i => i.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("playlist_item_organization_id_fkey");
        e.HasOne<Playlist>().WithMany().HasForeignKey(i => i.PlaylistId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("playlist_item_playlist_id_fkey");
        // Deleting an advertisement is blocked while a playlist uses it (§4.2).
        e.HasOne<Advertisement>().WithMany().HasForeignKey(i => i.AdvertisementId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("playlist_item_advertisement_id_fkey");
        // (playlist_id, position) is unique through the DEFERRABLE INITIALLY DEFERRED constraint
        // playlist_item_position_key, which the migration adds in SQL. It is deliberately not in the
        // model: a unique index here makes EF order UPDATE batches around it and throw "circular
        // dependency" on a swap, and a later migration would try to DROP INDEX a constraint.
        // The deletion guard on advertisement (§4.2).
        e.HasIndex(i => i.AdvertisementId).HasDatabaseName("playlist_item_ad_idx");
    }
}
