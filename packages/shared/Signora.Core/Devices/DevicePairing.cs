using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;

namespace Signora.Core.Devices;

/// <summary>
/// A pairing request from an unclaimed device (database-schema.md §2.2, sync-protocol.md §3.2).
/// A platform table: it has no tenant until it is claimed, and <see cref="OrganizationId"/> only
/// records the claim (§3).
/// </summary>
public sealed class DevicePairing : Entity, IHasCreatedAt
{
    /// <summary>8 symbols of Crockford base32, unique among unclaimed pairings.</summary>
    public required string Code { get; init; }

    /// <summary>The raw 32-byte Ed25519 public key.</summary>
    public required byte[] PublicKey { get; init; }

    /// <summary>Lowercase hex of sha256(<see cref="PublicKey"/>).</summary>
    public required string KeyFingerprint { get; init; }

    /// <summary>Model, serial, MACs and player version as a JSON object (<c>jsonb</c>), for display only.</summary>
    public string DeviceInfo { get; init; } = "{}";

    public IPAddress? RequesterIp { get; init; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Created plus 15 minutes.</summary>
    public DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? ClaimedAt { get; set; }
    public Guid? ClaimedBy { get; set; }
    public Guid? OrganizationId { get; set; }
    public Guid? DeviceId { get; set; }
}

internal sealed class DevicePairingConfiguration : IEntityTypeConfiguration<DevicePairing>
{
    public void Configure(EntityTypeBuilder<DevicePairing> e)
    {
        e.ToTable("device_pairing", t =>
        {
            t.HasCheckConstraint("device_pairing_code_check", "code ~ '^[0-9A-HJKMNP-TV-Z]{8}$'");
            t.HasCheckConstraint("device_pairing_public_key_check", "length(public_key) = 32");
            t.HasCheckConstraint("device_pairing_key_fingerprint_check", "key_fingerprint ~ '^[0-9a-f]{64}$'");
        });
        e.Property(p => p.DeviceInfo).HasColumnType("jsonb").HasDefaultValueSql("'{}'");
        e.HasOne<AppUser>().WithMany().HasForeignKey(p => p.ClaimedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_pairing_claimed_by_fkey");
        e.HasOne<Organization>().WithMany().HasForeignKey(p => p.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_pairing_organization_id_fkey");
        e.HasOne<Device>().WithMany().HasForeignKey(p => p.DeviceId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_pairing_device_id_fkey");
        // A code identifies one open pairing; a claimed code stops matching and may be reused.
        e.HasIndex(p => p.Code).IsUnique().HasFilter("claimed_at IS NULL").HasDatabaseName("device_pairing_open_code_key");
        // The token exchange finds the latest pairing for a key.
        e.HasIndex(p => new { p.KeyFingerprint, p.CreatedAt })
            .IsDescending(false, true)
            .HasDatabaseName("device_pairing_fingerprint_idx");
    }
}
