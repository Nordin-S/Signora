using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Playlists;

/// <summary>An ordered list of advertisements (database-schema.md §2.5). Its items are replaced as a whole.</summary>
public sealed class Playlist : Entity, IHasCreatedAt, IHasUpdatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public required string Name { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL <c>xmin</c>; the management API exposes it as the ETag.</summary>
    public uint Version { get; private set; }
}

internal sealed class PlaylistConfiguration : IEntityTypeConfiguration<Playlist>
{
    public void Configure(EntityTypeBuilder<Playlist> e)
    {
        e.ToTable("playlist", t => t.HasCheckConstraint("playlist_name_check", "length(name) BETWEEN 1 AND 200"));
        e.HasOne<Organization>().WithMany().HasForeignKey(p => p.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("playlist_organization_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(p => p.CreatedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("playlist_created_by_fkey");
        // The playlist list sorts by name.
        e.HasIndex(p => new { p.OrganizationId, p.Name }).HasDatabaseName("playlist_org_name_idx");
        e.Property(p => p.Version).IsRowVersion();
    }
}
