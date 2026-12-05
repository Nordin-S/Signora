using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;

namespace Signora.Core.Releases;

/// <summary>Uploaded until a platform admin publishes it; one release is current; the previous ones are retired.</summary>
public enum PlayerReleaseStatus
{
    Uploaded,
    Current,
    Retired,
}

/// <summary>
/// A signed player bundle (database-schema.md §2.9). A platform table: global, no organization. The
/// signature is made offline (D28) and only stored here; the server never holds a signing key.
/// </summary>
public sealed class PlayerRelease : Entity, IHasCreatedAt
{
    /// <summary><c>major.minor.patch</c>, unique.</summary>
    public required string Version { get; init; }

    /// <summary><see cref="KeyFor"/>, stored so that the key never has to be derived again.</summary>
    public required string StorageKey { get; init; }

    public required string Sha256 { get; init; }
    public long SizeBytes { get; init; }

    /// <summary>Base64 Ed25519 over <c>signora-release-v1\n{version}\n{sha256}</c> (sync-protocol.md §12).</summary>
    public required string Signature { get; init; }

    public required string SigningKeyId { get; init; }
    public PlayerReleaseStatus Status { get; set; } = PlayerReleaseStatus.Uploaded;
    public string? Notes { get; init; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; init; }
    public DateTimeOffset? PublishedAt { get; set; }

    /// <summary>PostgreSQL <c>xmin</c>, the ETag of a response about this row.</summary>
    public uint RowVersion { get; private set; }

    /// <summary>
    /// Unique per release, so a presigned PUT of a deleted release cannot overwrite the bundle of a
    /// later one that reuses its version (security.md REL-1). Releases created before this kept
    /// <c>releases/signora-player-{version}-linux-aarch64.tar.zst</c> in their stored key.
    /// </summary>
    public static string KeyFor(Guid id, string version) => $"releases/{id}/signora-player-{version}-linux-aarch64.tar.zst";
}

internal sealed class PlayerReleaseConfiguration : IEntityTypeConfiguration<PlayerRelease>
{
    public void Configure(EntityTypeBuilder<PlayerRelease> e)
    {
        e.ToTable("player_release", t =>
        {
            t.HasCheckConstraint("player_release_version_check", @"version ~ '^\d+\.\d+\.\d+$'");
            t.HasCheckConstraint("player_release_sha256_check", "sha256 ~ '^[0-9a-f]{64}$'");
            t.HasCheckConstraint("player_release_status_check", "status IN ('uploaded','current','retired')");
        });
        // The SQL default lives only in the database (database-schema.md): re-add it by hand in any migration that alters this column.
        e.Property(r => r.Status)
            .HasConversion<SnakeCaseEnumConverter<PlayerReleaseStatus>>();
        e.HasIndex(r => r.Version).IsUnique().HasDatabaseName("player_release_version_key");
        // At most one current release (database-schema.md §2.9). The doc's index is over the constant
        // (true); EF cannot model an expression index, so the migration creates it by hand.
        e.Property(r => r.RowVersion).IsRowVersion();
        e.HasOne<AppUser>().WithMany().HasForeignKey(r => r.CreatedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("player_release_created_by_fkey");
    }
}
