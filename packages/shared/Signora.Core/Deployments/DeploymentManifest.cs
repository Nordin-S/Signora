using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Deployments;

/// <summary>
/// One manifest per distinct display configuration within a deployment (database-schema.md §2.6.1).
/// Immutable: the bytes are served as stored and <see cref="ContentHash"/> is the ETag.
/// </summary>
public sealed class DeploymentManifest : Entity, IHasCreatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid DeploymentId { get; set; }

    /// <summary>SHA-256 of the bytes of <see cref="ManifestJson"/>, lowercase hex.</summary>
    public required string ContentHash { get; init; }

    /// <summary>The exact text served to devices; <c>text</c>, never <c>jsonb</c>, which would reorder keys.</summary>
    public required string ManifestJson { get; init; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class DeploymentManifestConfiguration : IEntityTypeConfiguration<DeploymentManifest>
{
    public void Configure(EntityTypeBuilder<DeploymentManifest> e)
    {
        e.ToTable("deployment_manifest", t =>
            t.HasCheckConstraint("deployment_manifest_content_hash_check", "content_hash ~ '^[0-9a-f]{64}$'"));
        e.Property(m => m.ManifestJson).HasColumnType("text");
        e.HasOne<Organization>().WithMany().HasForeignKey(m => m.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("deployment_manifest_organization_id_fkey");
        e.HasOne<Deployment>().WithMany().HasForeignKey(m => m.DeploymentId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("deployment_manifest_deployment_id_fkey");
        e.HasIndex(m => new { m.DeploymentId, m.ContentHash }).IsUnique()
            .HasDatabaseName("deployment_manifest_deployment_id_content_hash_key");
    }
}
