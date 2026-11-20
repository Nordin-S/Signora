using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Devices;

/// <summary>
/// An opaque 15-minute device access token, stored only as its hash (database-schema.md §2.2,
/// decision D4). Revocation deletes the device's rows, so it takes effect on the next request.
/// </summary>
public sealed class DeviceAccessToken : IHasCreatedAt, ITenantOwned
{
    /// <summary>sha256 of the base64url token string's ASCII bytes, exactly as sent.</summary>
    public required byte[] TokenHash { get; init; }

    public Guid OrganizationId { get; set; }
    public Guid DeviceId { get; init; }
    public Guid CredentialId { get; init; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Created plus 15 minutes.</summary>
    public DateTimeOffset ExpiresAt { get; init; }
}

internal sealed class DeviceAccessTokenConfiguration : IEntityTypeConfiguration<DeviceAccessToken>
{
    public void Configure(EntityTypeBuilder<DeviceAccessToken> e)
    {
        e.ToTable("device_access_token", t => t.HasCheckConstraint(
            "device_access_token_token_hash_check",
            "length(token_hash) = 32"));
        e.HasKey(a => a.TokenHash);
        e.HasOne<Organization>().WithMany().HasForeignKey(a => a.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_access_token_organization_id_fkey");
        e.HasOne<Device>().WithMany().HasForeignKey(a => a.DeviceId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_access_token_device_id_fkey");
        e.HasOne<DeviceCredential>().WithMany().HasForeignKey(a => a.CredentialId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_access_token_credential_id_fkey");
        // Revocation deletes a device's tokens; PruneAuthArtifacts deletes expired ones.
        e.HasIndex(a => a.DeviceId).HasDatabaseName("device_access_token_device_idx");
        e.HasIndex(a => a.ExpiresAt).HasDatabaseName("device_access_token_expires_idx");
    }
}
