using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Deployments;

/// <summary>
/// An immutable content snapshot, one per publish (database-schema.md §2.6, §2.6.1). Never updated
/// after insert.
/// </summary>
public sealed class Deployment : Entity, IHasCreatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid CampaignId { get; set; }

    /// <summary>1, 2, 3 ... per campaign.</summary>
    public int Version { get; set; }

    /// <summary>As published; no foreign key, because the playlist may be deleted later.</summary>
    public Guid PlaylistId { get; set; }

    /// <summary>Resolved items and fallback as JSON (<c>jsonb</c>), for the UI and audit.</summary>
    public required string Snapshot { get; init; }

    /// <summary>The devices the publish targeted, including those that waited for renditions (D26).</summary>
    public required Guid[] TargetDeviceIds { get; init; }
    public int ItemCount { get; set; }

    /// <summary>The sum of the distinct rendition sizes.</summary>
    public long TotalBytes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
}

internal sealed class DeploymentConfiguration : IEntityTypeConfiguration<Deployment>
{
    public void Configure(EntityTypeBuilder<Deployment> e)
    {
        e.ToTable("deployment");
        e.Property(d => d.Snapshot).HasColumnType("jsonb");
        e.Property(d => d.TargetDeviceIds).HasColumnType("uuid[]");
        e.HasOne<Organization>().WithMany().HasForeignKey(d => d.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("deployment_organization_id_fkey");
        e.HasOne<Campaign>().WithMany().HasForeignKey(d => d.CampaignId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("deployment_campaign_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(d => d.CreatedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("deployment_created_by_fkey");
        e.HasIndex(d => new { d.CampaignId, d.Version }).IsUnique().HasDatabaseName("deployment_campaign_id_version_key");
        // The deployment history, newest first.
        e.HasIndex(d => new { d.OrganizationId, d.CreatedAt }).IsDescending(false, true)
            .HasDatabaseName("deployment_org_created_idx");
    }
}
