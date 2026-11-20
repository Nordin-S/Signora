using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Testing;

namespace Signora.Core.Tests.CrossTenant;

/// <summary>
/// The recurring jobs of database-schema.md §4.1. They run like the worker runs them: without a
/// tenant, across every organization. Tests share the database, so each checks only its own rows.
/// </summary>
public sealed class MaintenanceJobTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PruneAuthArtifacts_deletes_expired_tokens_in_every_organization()
    {
        var now = DateTimeOffset.UtcNow;
        var a = await postgres.TenantAsync();
        var b = await postgres.TenantAsync();
        var expiredA = await TokenAsync(a.Organization.Id, now.AddMinutes(-1));
        var expiredB = await TokenAsync(b.Organization.Id, now.AddMinutes(-1));
        var live = await TokenAsync(a.Organization.Id, now.AddMinutes(10));

        await RunAsync(db => new PruneAuthArtifacts(db, TimeProvider.System, NullLogger<PruneAuthArtifacts>.Instance).RunAsync(Ct));

        await using var asA = postgres.CreateContext(a.Organization.Id);
        await using var asB = postgres.CreateContext(b.Organization.Id);
        Assert.False(await asA.DeviceAccessTokens.AnyAsync(t => t.TokenHash == expiredA, Ct));
        Assert.False(await asB.DeviceAccessTokens.AnyAsync(t => t.TokenHash == expiredB, Ct));
        Assert.True(await asA.DeviceAccessTokens.AnyAsync(t => t.TokenHash == live, Ct));
    }

    [Fact]
    public async Task PruneAuthArtifacts_deletes_consumed_and_expired_challenges()
    {
        var now = DateTimeOffset.UtcNow;
        var consumed = await ChallengeAsync(now.AddSeconds(60));
        var expired = await ChallengeAsync(now.AddSeconds(-1));
        var open = await ChallengeAsync(now.AddSeconds(60));
        await using (var db = postgres.CreateContext())
        {
            Assert.True(await db.DeviceAuthChallenges.TryConsumeAsync(consumed, now, Ct));
        }

        await RunAsync(db => new PruneAuthArtifacts(db, TimeProvider.System, NullLogger<PruneAuthArtifacts>.Instance).RunAsync(Ct));

        await using var check = postgres.CreateContext();
        var left = await check.DeviceAuthChallenges.Where(c => c.Id == consumed || c.Id == expired || c.Id == open).Select(c => c.Id).ToListAsync(Ct);
        Assert.Equal([open], left);
    }

    [Fact]
    public async Task PruneAuthArtifacts_deletes_pairings_unclaimed_for_24_hours()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = await postgres.TenantAsync();
        var (device, _) = await postgres.PairedDeviceAsync(tenant.Organization.Id);
        var stale = await PairingAsync(now.AddHours(-25));
        var recent = await PairingAsync(now.AddHours(-23));
        var claimed = await PairingAsync(now.AddHours(-25), claim: (tenant.Organization.Id, device.Id));

        await RunAsync(db => new PruneAuthArtifacts(db, TimeProvider.System, NullLogger<PruneAuthArtifacts>.Instance).RunAsync(Ct));

        await using var check = postgres.CreateContext();
        var left = await check.DevicePairings.Where(p => p.Id == stale || p.Id == recent || p.Id == claimed).Select(p => p.Id).ToListAsync(Ct);
        Assert.Equal(new[] { recent, claimed }.Order(), left.Order());
    }

    [Fact]
    public async Task PruneHeartbeats_deletes_samples_older_than_30_days_in_every_organization()
    {
        var now = DateTimeOffset.UtcNow;
        var a = await postgres.TenantAsync();
        var b = await postgres.TenantAsync();
        var oldA = await HeartbeatAsync(a.Organization.Id, now.AddDays(-31));
        var oldB = await HeartbeatAsync(b.Organization.Id, now.AddDays(-31));
        var recent = await HeartbeatAsync(a.Organization.Id, now.AddDays(-29));

        await RunAsync(db => new PruneHeartbeats(db, TimeProvider.System, NullLogger<PruneHeartbeats>.Instance).RunAsync(Ct));

        await using var asA = postgres.CreateContext(a.Organization.Id);
        await using var asB = postgres.CreateContext(b.Organization.Id);
        Assert.Equal([recent], await asA.DeviceHeartbeats.Where(h => h.Id == oldA || h.Id == recent).Select(h => h.Id).ToListAsync(Ct));
        Assert.False(await asB.DeviceHeartbeats.AnyAsync(h => h.Id == oldB, Ct));
    }

    /// <summary>As the worker runs a job: its own context, no tenant.</summary>
    private async Task RunAsync(Func<SignoraDbContext, Task> job)
    {
        await using var db = postgres.CreateContext();
        await job(db);
    }

    private async Task<byte[]> TokenAsync(Guid organizationId, DateTimeOffset expiresAt)
    {
        var (device, credential) = await postgres.PairedDeviceAsync(organizationId);
        var token = new DeviceAccessToken
        {
            TokenHash = RandomNumberGenerator.GetBytes(32),
            DeviceId = device.Id,
            CredentialId = credential.Id,
            ExpiresAt = expiresAt,
        };
        await using var db = postgres.CreateContext(organizationId);
        db.DeviceAccessTokens.Add(token);
        await db.SaveChangesAsync(Ct);
        return token.TokenHash;
    }

    private async Task<Guid> ChallengeAsync(DateTimeOffset expiresAt)
    {
        var challenge = new DeviceAuthChallenge { Nonce = RandomNumberGenerator.GetBytes(32), ExpiresAt = expiresAt };
        await using var db = postgres.CreateContext();
        db.DeviceAuthChallenges.Add(challenge);
        await db.SaveChangesAsync(Ct);
        return challenge.Id;
    }

    private async Task<Guid> PairingAsync(DateTimeOffset createdAt, (Guid OrganizationId, Guid DeviceId)? claim = null)
    {
        var (publicKey, fingerprint) = Seed.DeviceKey();
        var pairing = new DevicePairing
        {
            Code = RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", 8),
            PublicKey = publicKey,
            KeyFingerprint = fingerprint,
            ExpiresAt = createdAt.AddMinutes(15),
            ClaimedAt = claim is null ? null : createdAt.AddMinutes(1),
            OrganizationId = claim?.OrganizationId,
            DeviceId = claim?.DeviceId,
        };
        await using var db = postgres.CreateContext(time: new FixedTime(createdAt));
        db.DevicePairings.Add(pairing);
        await db.SaveChangesAsync(Ct);
        return pairing.Id;
    }

    private async Task<Guid> HeartbeatAsync(Guid organizationId, DateTimeOffset recordedAt)
    {
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var heartbeat = new DeviceHeartbeat { DeviceId = device.Id, RecordedAt = recordedAt, PlayerStatus = PlayerStatus.Idle };
        await using var db = postgres.CreateContext(organizationId);
        db.DeviceHeartbeats.Add(heartbeat);
        await db.SaveChangesAsync(Ct);
        return heartbeat.Id;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
