using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Core.Devices;
using Signora.Testing;

namespace Signora.Core.Tests.Database;

/// <summary>The constraints of database-schema.md §2.2 and §2.3 that carry security.</summary>
public sealed class DeviceSchemaTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>security.md TOK-1: a signed challenge cannot be replayed.</summary>
    [Fact]
    public async Task A_challenge_is_consumed_once()
    {
        var challenge = await ChallengeAsync(expiresIn: TimeSpan.FromSeconds(60));
        // A local time with an offset, which Npgsql would refuse unconverted.
        var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(2));

        await using var db = postgres.CreateContext();

        Assert.True(await db.DeviceAuthChallenges.TryConsumeAsync(challenge.Id, now, Ct));
        Assert.False(await db.DeviceAuthChallenges.TryConsumeAsync(challenge.Id, now, Ct));
    }

    /// <summary>security.md TOK-1: concurrent replays of one signed challenge; one wins.</summary>
    [Fact]
    public async Task Concurrent_attempts_consume_a_challenge_once()
    {
        var challenge = await ChallengeAsync(expiresIn: TimeSpan.FromSeconds(60));
        var now = DateTimeOffset.UtcNow;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var db = postgres.CreateContext();
            return await db.DeviceAuthChallenges.TryConsumeAsync(challenge.Id, now, Ct);
        }));

        Assert.Single(results, consumed => consumed);
    }

    [Fact]
    public async Task An_expired_or_unknown_challenge_cannot_be_consumed()
    {
        var challenge = await ChallengeAsync(expiresIn: TimeSpan.FromSeconds(-1));

        await using var db = postgres.CreateContext();

        Assert.False(await db.DeviceAuthChallenges.TryConsumeAsync(challenge.Id, DateTimeOffset.UtcNow, Ct));
        Assert.False(await db.DeviceAuthChallenges.TryConsumeAsync(Guid.CreateVersion7(), DateTimeOffset.UtcNow, Ct));
    }

    [Fact]
    public async Task A_device_has_at_most_one_active_credential()
    {
        var tenant = await postgres.TenantAsync();
        var (device, first) = await postgres.PairedDeviceAsync(tenant.Organization.Id);

        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            db.DeviceCredentials.Add(Credential(device.Id, CredentialStatus.Active));
            await AssertViolatesAsync(db, PostgresErrorCodes.UniqueViolation, "device_credential_one_active_key");
        }

        // Revoked, then re-claimed with a new key: the old credential stays as history.
        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            await db.DeviceCredentials.Where(c => c.Id == first.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, CredentialStatus.Revoked), Ct);
            db.DeviceCredentials.Add(Credential(device.Id, CredentialStatus.Active));
            await db.SaveChangesAsync(Ct);
        }

        await using var check = postgres.CreateContext(tenant.Organization.Id);
        Assert.Equal(2, await check.DeviceCredentials.CountAsync(c => c.DeviceId == device.Id, Ct));
    }

    [Fact]
    public async Task A_key_is_bound_once_across_organizations()
    {
        var a = await postgres.TenantAsync();
        var b = await postgres.TenantAsync();
        var (_, credential) = await postgres.PairedDeviceAsync(a.Organization.Id);
        var (other, _) = await postgres.PairedDeviceAsync(b.Organization.Id);

        await using var db = postgres.CreateContext(b.Organization.Id);
        db.DeviceCredentials.Add(new DeviceCredential
        {
            DeviceId = other.Id,
            PublicKey = credential.PublicKey,
            KeyFingerprint = credential.KeyFingerprint,
            Status = CredentialStatus.Revoked,
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.UniqueViolation, "device_credential_key_fingerprint_key");
    }

    [Fact]
    public async Task A_code_is_unique_among_open_pairings_only()
    {
        var code = NewCode();
        var open = Pairing(code);
        await using (var db = postgres.CreateContext())
        {
            db.DevicePairings.Add(open);
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = postgres.CreateContext())
        {
            db.DevicePairings.Add(Pairing(code));
            await AssertViolatesAsync(db, PostgresErrorCodes.UniqueViolation, "device_pairing_open_code_key");
        }

        // Once claimed, the code stops matching and may be issued again.
        await using (var db = postgres.CreateContext())
        {
            await db.DevicePairings.Where(p => p.Id == open.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.ClaimedAt, DateTimeOffset.UtcNow), Ct);
            db.DevicePairings.Add(Pairing(code));
            await db.SaveChangesAsync(Ct);
        }
    }

    public static TheoryData<string, int, string> MalformedPairings => new()
    {
        { "7KQ3M9XI", 32, "device_pairing_code_check" },        // I is not Crockford base32
        { "7kq3m9xd", 32, "device_pairing_code_check" },        // lowercase
        { "7KQ3M9X", 32, "device_pairing_code_check" },         // 7 symbols
        { "7KQ3M9XD", 31, "device_pairing_public_key_check" },  // not a raw Ed25519 key
    };

    [Theory]
    [MemberData(nameof(MalformedPairings))]
    public async Task Malformed_pairings_are_rejected(string code, int keyLength, string constraint)
    {
        var publicKey = RandomNumberGenerator.GetBytes(keyLength);
        await using var db = postgres.CreateContext();
        db.DevicePairings.Add(new DevicePairing
        {
            Code = code,
            PublicKey = publicKey,
            KeyFingerprint = Convert.ToHexStringLower(SHA256.HashData(publicKey)),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.CheckViolation, constraint);
    }

    [Fact]
    public async Task A_fingerprint_must_be_lowercase_hex_sha256()
    {
        var tenant = await postgres.TenantAsync();
        var (device, _) = await postgres.PairedDeviceAsync(tenant.Organization.Id);
        var (publicKey, fingerprint) = Seed.DeviceKey();

        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.DeviceCredentials.Add(new DeviceCredential
        {
            DeviceId = device.Id,
            PublicKey = publicKey,
            KeyFingerprint = fingerprint.ToUpperInvariant(),
            Status = CredentialStatus.Revoked,
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.CheckViolation, "device_credential_key_fingerprint_check");
    }

    [Fact]
    public async Task Device_state_round_trips_and_leaves_room_for_hot_updates()
    {
        var tenant = await postgres.TenantAsync();
        var (device, _) = await postgres.PairedDeviceAsync(tenant.Organization.Id);
        var seen = DateTimeOffset.UtcNow;
        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            db.DeviceStates.Add(new DeviceState
            {
                DeviceId = device.Id,
                LastSeenAt = seen,
                PlayerStatus = PlayerStatus.Playing,
                Inventory = """{"os": "Debian GNU/Linux 13 (trixie)"}""",
            });
            await db.SaveChangesAsync(Ct);
        }

        await using var check = postgres.CreateContext(tenant.Organization.Id);
        var state = await check.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct);
        var options = await check.Database
            .SqlQuery<string[]>($"SELECT reloptions AS \"Value\" FROM pg_class WHERE relname = 'device_state'")
            .SingleAsync(Ct);

        Assert.Equal(tenant.Organization.Id, state.OrganizationId);
        Assert.Equal(PlayerStatus.Playing, state.PlayerStatus);
        Assert.Null(state.SyncState);
        Assert.Contains("fillfactor=70", options);
    }

    private async Task<DeviceAuthChallenge> ChallengeAsync(TimeSpan expiresIn)
    {
        var challenge = new DeviceAuthChallenge
        {
            Nonce = RandomNumberGenerator.GetBytes(32),
            ExpiresAt = DateTimeOffset.UtcNow + expiresIn,
        };
        await using var db = postgres.CreateContext();
        db.DeviceAuthChallenges.Add(challenge);
        await db.SaveChangesAsync(Ct);
        return challenge;
    }

    private static DeviceCredential Credential(Guid deviceId, CredentialStatus status)
    {
        var (publicKey, fingerprint) = Seed.DeviceKey();
        return new DeviceCredential { DeviceId = deviceId, PublicKey = publicKey, KeyFingerprint = fingerprint, Status = status };
    }

    private static DevicePairing Pairing(string code)
    {
        var (publicKey, fingerprint) = Seed.DeviceKey();
        return new DevicePairing
        {
            Code = code,
            PublicKey = publicKey,
            KeyFingerprint = fingerprint,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
        };
    }

    /// <summary>A random code; tests share the database, so codes must not collide.</summary>
    private static string NewCode() => RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", 8);

    private static async Task AssertViolatesAsync(DbContext db, string sqlState, string constraint)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        var postgresError = Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(sqlState, postgresError.SqlState);
        Assert.Equal(constraint, postgresError.ConstraintName);
    }
}
