using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Deployments;

/// <summary>
/// A device in a campaign's audience (database-schema.md §2.6). A device is a target of at most one
/// campaign (D10), which the unique index on <see cref="DeviceId"/> enforces.
/// </summary>
public sealed class CampaignTarget : ITenantOwned
{
    public Guid CampaignId { get; init; }
    public Guid DeviceId { get; init; }
    public Guid OrganizationId { get; set; }
    public DateTimeOffset AddedAt { get; set; }
}

internal sealed class CampaignTargetConfiguration : IEntityTypeConfiguration<CampaignTarget>
{
    public void Configure(EntityTypeBuilder<CampaignTarget> e)
    {
        e.ToTable("campaign_target");
        e.HasKey(t => new { t.CampaignId, t.DeviceId });
        e.Property(t => t.AddedAt).HasDefaultValueSql("now()");
        e.HasOne<Organization>().WithMany().HasForeignKey(t => t.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("campaign_target_organization_id_fkey");
        e.HasOne<Campaign>().WithMany().HasForeignKey(t => t.CampaignId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("campaign_target_campaign_id_fkey");
        e.HasOne<Device>().WithMany().HasForeignKey(t => t.DeviceId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("campaign_target_device_id_fkey");
        e.HasIndex(t => t.DeviceId).IsUnique().HasDatabaseName("campaign_target_device_key");
    }
}
