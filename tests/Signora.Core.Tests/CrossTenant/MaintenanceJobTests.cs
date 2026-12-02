using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Core.Tests.CrossTenant;

/// <summary>
/// The recurring jobs of database-schema.md §4.1. They run like the worker runs them: without a
/// tenant, across every organization. They delete other tests' rows too, so each test gets a
/// database of its own.
/// </summary>
public sealed class MaintenanceJobTests(PostgresFixture postgres) : IAsyncLifetime
{
    private string _database = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await postgres.CreateDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task PruneAuthArtifacts_deletes_expired_tokens_in_every_organization()
    {
        var now = DateTimeOffset.UtcNow;
        var a = await OrganizationAsync();
        var b = await OrganizationAsync();
        var expiredA = await TokenAsync(a, now.AddMinutes(-1));
        var expiredB = await TokenAsync(b, now.AddMinutes(-1));
        var live = await TokenAsync(a, now.AddMinutes(10));

        await RunAsync(db => new PruneAuthArtifacts(db, TimeProvider.System, NullLogger<PruneAuthArtifacts>.Instance).RunAsync(Ct));

        await using var asA = Db(a);
        await using var asB = Db(b);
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
        await using (var db = Db())
        {
            Assert.True(await db.DeviceAuthChallenges.TryConsumeAsync(consumed, now, Ct));
        }

        await RunAsync(db => new PruneAuthArtifacts(db, TimeProvider.System, NullLogger<PruneAuthArtifacts>.Instance).RunAsync(Ct));

        await using var check = Db();
        Assert.Equal([open], await check.DeviceAuthChallenges.Select(c => c.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task PruneAuthArtifacts_deletes_pairings_unclaimed_for_24_hours()
    {
        var now = DateTimeOffset.UtcNow;
        var organization = await OrganizationAsync();
        var (device, _) = await PairedDeviceAsync(organization);
        var stale = await PairingAsync(now.AddHours(-25));
        var recent = await PairingAsync(now.AddHours(-23));
        var claimed = await PairingAsync(now.AddHours(-25), claim: (organization, device.Id));

        await RunAsync(db => new PruneAuthArtifacts(db, TimeProvider.System, NullLogger<PruneAuthArtifacts>.Instance).RunAsync(Ct));

        await using var check = Db();
        var left = await check.DevicePairings.Select(p => p.Id).ToListAsync(Ct);
        Assert.Equal(new[] { recent, claimed }.Order(), left.Order());
        Assert.DoesNotContain(stale, left);
    }

    [Fact]
    public async Task PruneHeartbeats_deletes_samples_older_than_30_days_in_every_organization()
    {
        var now = DateTimeOffset.UtcNow;
        var a = await OrganizationAsync();
        var b = await OrganizationAsync();
        var oldA = await HeartbeatAsync(a, now.AddDays(-31));
        var oldB = await HeartbeatAsync(b, now.AddDays(-31));
        var recent = await HeartbeatAsync(a, now.AddDays(-29));

        await RunAsync(db => new PruneHeartbeats(db, TimeProvider.System, NullLogger<PruneHeartbeats>.Instance).RunAsync(Ct));

        await using var asA = Db(a);
        await using var asB = Db(b);
        Assert.Equal([recent], await asA.DeviceHeartbeats.Where(h => h.Id == oldA || h.Id == recent).Select(h => h.Id).ToListAsync(Ct));
        Assert.False(await asB.DeviceHeartbeats.AnyAsync(h => h.Id == oldB, Ct));
    }

    [Fact]
    public async Task ExpireCommands_expires_open_commands_past_their_expiry_in_every_organization_and_keeps_answers()
    {
        var now = DateTimeOffset.UtcNow;
        var a = await OrganizationAsync();
        var b = await OrganizationAsync();
        var lateA = await CommandAsync(a, DeviceCommandStatus.Pending, now.AddMinutes(-1));
        var lateB = await CommandAsync(b, DeviceCommandStatus.Delivered, now.AddMinutes(-1));
        var live = await CommandAsync(a, DeviceCommandStatus.Pending, now.AddHours(1));
        var answered = await CommandAsync(a, DeviceCommandStatus.Succeeded, now.AddMinutes(-1));

        await RunAsync(db => new ExpireCommands(db, TimeProvider.System, NullLogger<ExpireCommands>.Instance).RunAsync(Ct));

        await using var asA = Db(a);
        await using var asB = Db(b);
        var rows = (await asA.DeviceCommands.ToListAsync(Ct)).ToDictionary(c => c.Id);
        Assert.Equal(DeviceCommandStatus.Expired, rows[lateA].Status);
        Assert.NotNull(rows[lateA].CompletedAt);
        Assert.Equal(DeviceCommandStatus.Pending, rows[live].Status);
        Assert.Equal(DeviceCommandStatus.Succeeded, rows[answered].Status);
        Assert.Equal(DeviceCommandStatus.Expired, (await asB.DeviceCommands.SingleAsync(c => c.Id == lateB, Ct)).Status);
    }

    [Fact]
    public async Task ExpireCommands_prunes_log_bundle_rows_older_than_30_days()
    {
        var a = await OrganizationAsync();
        var (device, _) = await PairedDeviceAsync(a);
        var old = new DeviceLogUpload { DeviceId = device.Id, StorageKey = "logs/a/old.jsonl.gz", SizeBytes = 1 };
        var recent = new DeviceLogUpload { DeviceId = device.Id, StorageKey = "logs/a/recent.jsonl.gz", SizeBytes = 1 };
        await using (var db = Db(a))
        {
            db.DeviceLogUploads.AddRange(old, recent);
            await db.SaveChangesAsync(Ct);
            await db.Database.ExecuteSqlAsync($"UPDATE device_log_upload SET created_at = now() - interval '31 days' WHERE id = {old.Id}", Ct);
            await db.Database.ExecuteSqlAsync($"UPDATE device_log_upload SET created_at = now() - interval '29 days' WHERE id = {recent.Id}", Ct);
        }

        await RunAsync(db => new ExpireCommands(db, TimeProvider.System, NullLogger<ExpireCommands>.Instance).RunAsync(Ct));

        await using var check = Db(a);
        Assert.Equal([recent.Id], await check.DeviceLogUploads.Select(u => u.Id).ToListAsync(Ct));
    }

    private async Task<Guid> CommandAsync(Guid organizationId, DeviceCommandStatus status, DateTimeOffset expiresAt)
    {
        var (device, _) = await PairedDeviceAsync(organizationId);
        var command = new DeviceCommand
        {
            DeviceId = device.Id,
            Type = DeviceCommandType.Reboot,
            Payload = "{}",
            Status = status,
            ExpiresAt = expiresAt,
        };
        await using var db = Db(organizationId);
        db.DeviceCommands.Add(command);
        await db.SaveChangesAsync(Ct);
        return command.Id;
    }

    private SignoraDbContext Db(Guid? organizationId = null, TimeProvider? time = null) =>
        PostgresFixture.CreateContext(_database, organizationId, time);

    /// <summary>As the worker runs a job: its own context, no tenant.</summary>
    private async Task RunAsync(Func<SignoraDbContext, Task> job)
    {
        await using var db = Db();
        await job(db);
    }

    private async Task<Guid> OrganizationAsync()
    {
        var organization = new Organization { Name = "Tenant " + Guid.CreateVersion7().ToString("N")[^8..] };
        await using var db = Db();
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        return organization.Id;
    }

    private async Task<(Device Device, DeviceCredential Credential)> PairedDeviceAsync(Guid organizationId)
    {
        var (device, credential) = Seed.PairedDevice();
        await using var db = Db(organizationId);
        db.AddRange(device, credential);
        await db.SaveChangesAsync(Ct);
        return (device, credential);
    }

    private async Task<byte[]> TokenAsync(Guid organizationId, DateTimeOffset expiresAt)
    {
        var (device, credential) = await PairedDeviceAsync(organizationId);
        var token = new DeviceAccessToken
        {
            TokenHash = RandomNumberGenerator.GetBytes(32),
            DeviceId = device.Id,
            CredentialId = credential.Id,
            ExpiresAt = expiresAt,
        };
        await using var db = Db(organizationId);
        db.DeviceAccessTokens.Add(token);
        await db.SaveChangesAsync(Ct);
        return token.TokenHash;
    }

    private async Task<Guid> ChallengeAsync(DateTimeOffset expiresAt)
    {
        var challenge = new DeviceAuthChallenge { Nonce = RandomNumberGenerator.GetBytes(32), ExpiresAt = expiresAt };
        await using var db = Db();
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
        await using var db = Db(time: new FixedTime(createdAt));
        db.DevicePairings.Add(pairing);
        await db.SaveChangesAsync(Ct);
        return pairing.Id;
    }

    private async Task<Guid> HeartbeatAsync(Guid organizationId, DateTimeOffset recordedAt)
    {
        var (device, _) = await PairedDeviceAsync(organizationId);
        var heartbeat = new DeviceHeartbeat { DeviceId = device.Id, RecordedAt = recordedAt, PlayerStatus = PlayerStatus.Idle };
        await using var db = Db(organizationId);
        db.DeviceHeartbeats.Add(heartbeat);
        await db.SaveChangesAsync(Ct);
        return heartbeat.Id;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
