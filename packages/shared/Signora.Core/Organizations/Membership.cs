using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Tenancy;

namespace Signora.Core.Organizations;

/// <summary>The four roles, lowest first (api-spec.md §3).</summary>
public enum Role
{
    Viewer,
    Editor,
    Administrator,
    Owner,
}

/// <summary>A user's role in one organization (database-schema.md §2.1).</summary>
public sealed class Membership : Entity, IHasCreatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public Role Role { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }

    public uint Version { get; private set; }
}

internal sealed class MembershipConfiguration : IEntityTypeConfiguration<Membership>
{
    public void Configure(EntityTypeBuilder<Membership> e)
    {
        e.ToTable("membership", t => t.HasCheckConstraint(
            "membership_role_check",
            "role IN ('owner','administrator','editor','viewer')"));
        e.Property(m => m.Role).HasConversion<SnakeCaseEnumConverter<Role>>();
        e.HasOne<Organization>().WithMany().HasForeignKey(m => m.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("membership_organization_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(m => m.UserId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("membership_user_id_fkey");
        // Who granted the role is informational; deleting that user must not be blocked by it.
        e.HasOne<AppUser>().WithMany().HasForeignKey(m => m.CreatedBy)
            .OnDelete(DeleteBehavior.SetNull).HasConstraintName("membership_created_by_fkey");
        e.HasIndex(m => new { m.OrganizationId, m.UserId }).IsUnique()
            .HasDatabaseName("membership_organization_id_user_id_key");
        // The role is read from membership by user on every request (api-spec.md §3).
        e.HasIndex(m => m.UserId).HasDatabaseName("membership_user_id_idx");
        e.Property(m => m.Version).IsRowVersion();
    }
}
