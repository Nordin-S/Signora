using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Devices;

public enum CredentialStatus
{
    Active,
    Revoked,
}

/// <summary>
/// A device's public key, bound by a claim (database-schema.md §2.2). At most one active
/// credential per device, and a key is bound at most once across all organizations.
/// </summary>
public sealed class DeviceCredential : Entity, IHasCreatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid DeviceId { get; init; }

    /// <summary>Always <c>ed25519</c>; the column leaves room for another algorithm.</summary>
    public string Algorithm { get; init; } = "ed25519";

    /// <summary>The raw 32-byte Ed25519 public key.</summary>
    public required byte[] PublicKey { get; init; }

    /// <summary>Lowercase hex of sha256(<see cref="PublicKey"/>).</summary>
    public required string KeyFingerprint { get; init; }

    public CredentialStatus Status { get; set; }

    /// <summary>The claimed pairing; null once that row is gone.</summary>
    public Guid? PairingId { get; init; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? RevokedBy { get; set; }
}

internal sealed class DeviceCredentialConfiguration : IEntityTypeConfiguration<DeviceCredential>
{
    public void Configure(EntityTypeBuilder<DeviceCredential> e)
    {
        e.ToTable("device_credential", t =>
        {
            t.HasCheckConstraint("device_credential_algorithm_check", "algorithm = 'ed25519'");
            t.HasCheckConstraint("device_credential_public_key_check", "length(public_key) = 32");
            t.HasCheckConstraint("device_credential_key_fingerprint_check", "key_fingerprint ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("device_credential_status_check", "status IN ('active','revoked')");
        });
        e.Property(c => c.Algorithm).HasDefaultValueSql("'ed25519'");
        e.Property(c => c.Status).HasConversion<SnakeCaseEnumConverter<CredentialStatus>>();
        e.HasOne<Organization>().WithMany().HasForeignKey(c => c.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_credential_organization_id_fkey");
        e.HasOne<Device>().WithMany().HasForeignKey(c => c.DeviceId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_credential_device_id_fkey");
        e.HasOne<DevicePairing>().WithMany().HasForeignKey(c => c.PairingId)
            .OnDelete(DeleteBehavior.SetNull).HasConstraintName("device_credential_pairing_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(c => c.RevokedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_credential_revoked_by_fkey");
        // The token exchange finds the credential by fingerprint; a key is bound once, platform-wide.
        e.HasIndex(c => c.KeyFingerprint).IsUnique().HasDatabaseName("device_credential_key_fingerprint_key");
        e.HasIndex(c => c.DeviceId).IsUnique().HasFilter("status = 'active'").HasDatabaseName("device_credential_one_active_key");
    }
}
