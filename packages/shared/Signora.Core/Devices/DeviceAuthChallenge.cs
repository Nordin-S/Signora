using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;

namespace Signora.Core.Devices;

/// <summary>
/// A single-use nonce for the token exchange (database-schema.md §2.2, sync-protocol.md §3.3).
/// A platform table: the device is not known until the signature verifies.
/// </summary>
public sealed class DeviceAuthChallenge : Entity, IHasCreatedAt
{
    /// <summary>32 random bytes.</summary>
    public required byte[] Nonce { get; init; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Created plus 60 seconds.</summary>
    public DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? ConsumedAt { get; private set; }
}

public static class DeviceAuthChallengeQueries
{
    /// <summary>
    /// Marks an open challenge consumed in one conditional <c>UPDATE</c>, so of any number of
    /// attempts, concurrent or not, exactly one gets <c>true</c>. An expired, consumed or unknown
    /// challenge gets <c>false</c> (security.md TOK-1).
    /// </summary>
    public static async Task<bool> TryConsumeAsync(
        this DbSet<DeviceAuthChallenge> challenges,
        Guid challengeId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        // Npgsql writes timestamptz only with a zero offset.
        now = now.ToUniversalTime();
        return await challenges
            .Where(c => c.Id == challengeId && c.ConsumedAt == null && c.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConsumedAt, now), ct) == 1;
    }
}

internal sealed class DeviceAuthChallengeConfiguration : IEntityTypeConfiguration<DeviceAuthChallenge>
{
    public void Configure(EntityTypeBuilder<DeviceAuthChallenge> e) =>
        e.ToTable("device_auth_challenge", t => t.HasCheckConstraint("device_auth_challenge_nonce_check", "length(nonce) = 32"));
}
