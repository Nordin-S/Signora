using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Playlists;
using Signora.Core.Tenancy;

namespace Signora.Core.Deployments;

/// <summary>A playlist with an intended audience (database-schema.md §2.6).</summary>
public sealed class Campaign : Entity, IHasCreatedAt, IHasUpdatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public required string Name { get; set; }
    public Guid PlaylistId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL <c>xmin</c>; the management API exposes it as the ETag.</summary>
    public uint Version { get; private set; }
}

internal sealed class CampaignConfiguration : IEntityTypeConfiguration<Campaign>
{
    public void Configure(EntityTypeBuilder<Campaign> e)
    {
        e.ToTable("campaign", t => t.HasCheckConstraint("campaign_name_check", "length(name) BETWEEN 1 AND 200"));
        e.HasOne<Organization>().WithMany().HasForeignKey(c => c.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("campaign_organization_id_fkey");
        // Deleting a playlist is blocked while a campaign uses it (§4.2).
        e.HasOne<Playlist>().WithMany().HasForeignKey(c => c.PlaylistId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("campaign_playlist_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(c => c.CreatedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("campaign_created_by_fkey");
        e.Property(c => c.Version).IsRowVersion();
    }
}
