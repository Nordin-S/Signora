using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Signora.Api.Devices;
using Signora.Api.Hosting;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Tenancy;
using Signora.Testing;
using static Signora.Api.Tests.Devices.PairingTests;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// <c>POST /device/v1/token/challenge</c>, <c>/token</c> and the device token scheme (api-spec.md §8.1,
/// sync-protocol.md §3.3; security.md TOK-1 to TOK-4, TOK-8, DEV-2).
/// </summary>
public sealed class TokenTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A token-authenticated probe answering with the request's device and tenant.</summary>
    private static void MapProbe(WebApplication app) =>
        app.MapDeviceApi().RequireDeviceToken().MapGet("/probe", (HttpContext http, TenantContext tenant) =>
            $"{http.User.FindFirst(Core.Auth.SignoraClaimTypes.DeviceId)?.Value} {tenant.OrganizationId}");

    private Task<WebApplication> StartAsync() => TestApi.StartAsync(MapProbe, connectionString: postgres.AppConnectionString);

    [Fact]
    public async Task A_challenge_is_32_random_bytes_valid_60_seconds()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        var (id, nonce) = await TestDevice.ChallengeAsync(client);

        Assert.Equal(32, Base64Url.DecodeFromChars(nonce).Length);
        await using var db = postgres.CreateContext();
        var challenge = await db.DeviceAuthChallenges.SingleAsync(c => c.Id == id, Ct);
        Assert.InRange(challenge.ExpiresAt - challenge.CreatedAt, TimeSpan.FromSeconds(59), TimeSpan.FromSeconds(61));
        Assert.Null(challenge.ConsumedAt);
    }

    [Fact]
    public async Task A_claimed_key_gets_a_token_that_authenticates_as_its_device()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        var (row, credential) = await device.ClaimAsync(postgres, tenant.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await device.TokenAsync(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var token = body.GetProperty("accessToken").GetString()!;
        Assert.Equal(32, Base64Url.DecodeFromChars(token).Length);
        Assert.Equal(900, body.GetProperty("expiresInSeconds").GetInt32());
        Assert.Equal(row.Id, body.GetProperty("deviceId").GetGuid());
        Assert.Equal(tenant.Organization.Id, body.GetProperty("organizationId").GetGuid());

        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            // Only the hash of the ASCII string is stored.
            var stored = await db.DeviceAccessTokens.SingleAsync(t => t.DeviceId == row.Id, Ct);
            Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(token)), stored.TokenHash);
            Assert.Equal(credential.Id, stored.CredentialId);
            Assert.NotNull((await db.DeviceCredentials.SingleAsync(c => c.Id == credential.Id, Ct)).LastUsedAt);
        }

        using var probe = await ProbeAsync(client, token);
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        Assert.Equal($"{row.Id} {tenant.Organization.Id}", await probe.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task An_unclaimed_key_is_pending_until_its_pairing_expires()
    {
        var device = new TestDevice();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using (var paired = await device.PairAsync(client))
        {
            Assert.Equal(HttpStatusCode.Created, paired.StatusCode);
        }

        using var pending = await device.TokenAsync(client);

        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        var problem = await pending.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("pairing_pending", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("pairingExpiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow);

        await ExpirePairingsAsync(device);
        using var expired = await device.TokenAsync(client);
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
        Assert.Equal("pairing_expired", await ProblemCodeAsync(expired));
    }

    [Fact]
    public async Task An_unknown_key_is_401_unknown_key()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await new TestDevice().TokenAsync(client);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unknown_key", await ProblemCodeAsync(response));
    }

    /// <summary>TOK-8: three denied attempts, one audit row.</summary>
    [Fact]
    public async Task A_revoked_key_is_403_and_audited_once_per_window()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        var (row, credential) = await device.ClaimAsync(postgres, tenant.Organization.Id, CredentialStatus.Revoked);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        for (var i = 0; i < 3; i++)
        {
            using var response = await device.TokenAsync(client);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal("device_revoked", await ProblemCodeAsync(response));
        }

        await using var db = postgres.CreateContext(tenant.Organization.Id);
        var audit = await db.AuditLog.Where(a => a.Action == "device.token_denied" && a.TargetId == row.Id).ToListAsync(Ct);
        var entry = Assert.Single(audit);
        Assert.Equal("device", entry.TargetType);
        Assert.Contains(credential.Id.ToString(), entry.Details, StringComparison.Ordinal);
        Assert.Equal(tenant.Organization.Id, entry.OrganizationId);
        Assert.Empty(await db.DeviceAccessTokens.Where(t => t.DeviceId == row.Id).ToListAsync(Ct));
    }

    public enum KeyState
    {
        Pending,
        Expired,
        Revoked,
    }

    /// <summary>TOK-4: no pairing or revocation state without a signature from the key.</summary>
    [Theory]
    [InlineData(KeyState.Pending)]
    [InlineData(KeyState.Expired)]
    [InlineData(KeyState.Revoked)]
    public async Task Without_a_valid_signature_no_state_is_revealed(KeyState state)
    {
        var device = new TestDevice();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        if (state == KeyState.Revoked)
        {
            var tenant = await postgres.TenantAsync();
            await device.ClaimAsync(postgres, tenant.Organization.Id, CredentialStatus.Revoked);
        }
        else
        {
            using var paired = await device.PairAsync(client);
            if (state == KeyState.Expired)
            {
                await ExpirePairingsAsync(device);
            }
        }

        var stranger = new TestDevice();
        using var response = await device.TokenAsync(client, (id, nonce) =>
            Base64Url.EncodeToString(stranger.SignBytes(TestDevice.Message(id, nonce, device.Fingerprint))));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("challenge_invalid", await ProblemCodeAsync(response));
    }

    /// <summary>TOK-1: a challenge works once, also under concurrent use.</summary>
    [Fact]
    public async Task A_challenge_is_used_once()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        var (id, nonce) = await TestDevice.ChallengeAsync(client);
        var signature = device.Sign(id, nonce);
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => device.TokenAsync(client, id, signature)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        foreach (var rejected in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            Assert.Equal("challenge_invalid", await ProblemCodeAsync(rejected));
        }

        using var replay = await device.TokenAsync(client, id, signature);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task An_expired_or_unknown_challenge_is_rejected()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id);
        var expired = new DeviceAuthChallenge { Nonce = RandomNumberGenerator.GetBytes(32), ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
        await using (var db = postgres.CreateContext())
        {
            db.DeviceAuthChallenges.Add(expired);
            await db.SaveChangesAsync(Ct);
        }

        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        foreach (var id in new[] { expired.Id, Guid.CreateVersion7() })
        {
            using var response = await device.TokenAsync(client, id, device.Sign(id, Base64Url.EncodeToString(expired.Nonce)));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("challenge_invalid", await ProblemCodeAsync(response));
        }
    }

    /// <summary>TOK-2: the key's signature over anything but the domain-separated message is useless.</summary>
    [Fact]
    public async Task A_signature_without_the_domain_prefix_is_rejected()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var bareNonce = await device.TokenAsync(client, (_, nonce) =>
            Base64Url.EncodeToString(device.SignBytes(Base64Url.DecodeFromChars(nonce))));
        using var noPrefix = await device.TokenAsync(client, (id, nonce) =>
            Base64Url.EncodeToString(device.SignBytes(Encoding.UTF8.GetBytes($"{id}\n{nonce}\n{device.Fingerprint}"))));

        Assert.Equal("challenge_invalid", await ProblemCodeAsync(bareNonce));
        Assert.Equal("challenge_invalid", await ProblemCodeAsync(noPrefix));
    }

    /// <summary>TOK-3: S + L verifies under a lax verifier; a strict one rejects it.</summary>
    [Fact]
    public async Task A_non_canonical_signature_is_rejected()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await device.TokenAsync(client, (id, nonce) =>
        {
            var signature = device.SignBytes(TestDevice.Message(id, nonce, device.Fingerprint));
            var order = BigInteger.Parse("7237005577332262213973186563042994240857116359379907606001950938285454250989", System.Globalization.CultureInfo.InvariantCulture);
            var s = new BigInteger(signature.AsSpan(32), isUnsigned: true) + order;
            Array.Clear(signature, 32, 32);
            s.ToByteArray(isUnsigned: true).CopyTo(signature, 32);
            return Base64Url.EncodeToString(signature);
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("challenge_invalid", await ProblemCodeAsync(response));
    }

    [Theory]
    [InlineData("""{"challengeId":"0193a000-0000-7000-8000-000000000000","keyFingerprint":"ABC","signature":"AA"}""")]
    [InlineData("""{"keyFingerprint":"0000000000000000000000000000000000000000000000000000000000000000","signature":"AA"}""")]
    [InlineData("""{"challengeId":"nope"}""")]
    public async Task A_malformed_token_request_is_400(string json)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(
            TestApi.DeviceHost + "/device/v1/token", new StringContent(json, Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await ProblemCodeAsync(response));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer not-a-token")]
    [InlineData("Bearer AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Requests_without_a_valid_token_are_401_token_invalid(string? authorization)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, TestApi.DeviceHost + "/device/v1/probe");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("token_invalid", await ProblemCodeAsync(response));
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task An_expired_token_is_401_token_expired()
    {
        var tenant = await postgres.TenantAsync();
        var (device, credential) = await postgres.PairedDeviceAsync(tenant.Organization.Id);
        var (token, hash) = DeviceTokenAuth.NewToken();
        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            db.DeviceAccessTokens.Add(new DeviceAccessToken
            {
                TokenHash = hash,
                DeviceId = device.Id,
                CredentialId = credential.Id,
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            });
            await db.SaveChangesAsync(Ct);
        }

        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await ProbeAsync(client, token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("token_expired", await ProblemCodeAsync(response));
    }

    /// <summary>TOK-6 (server side): the token lookup joins an active credential.</summary>
    [Fact]
    public async Task A_token_of_a_revoked_credential_is_401_at_once()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        var (_, credential) = await device.ClaimAsync(postgres, tenant.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var issued = await device.TokenAsync(client);
        var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;

        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            await db.DeviceCredentials.Where(c => c.Id == credential.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, CredentialStatus.Revoked), Ct);
        }

        using var response = await ProbeAsync(client, token);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("token_invalid", await ProblemCodeAsync(response));
    }

    /// <summary>DEV-2: a device token means nothing on the app host, and the device routes are not there.</summary>
    [Fact]
    public async Task Device_routes_answer_on_the_device_host_only()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var issued = await device.TokenAsync(client);
        var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;

        foreach (var path in new[] { "/device/v1/pairing", "/device/v1/token/challenge", "/device/v1/token" })
        {
            using var response = await client.PostAsync(TestApi.AppHost + path, JsonContent.Create(new { }), Ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, TestApi.AppHost + "/api/v1/organization");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var app401 = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, app401.StatusCode);

        // Every /device/v1 endpoint is bound to the device host only.
        var endpoints = app.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith(RouteGroups.DevicePrefix, StringComparison.Ordinal) == true)
            .ToList();
        Assert.NotEmpty(endpoints);
        Assert.All(endpoints, e => Assert.Equal(
            ["device.example.com"],
            e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHostMetadata>()?.Hosts));
    }

    /// <summary>Review fix: the fingerprint is no secret, so unverified attempts must not use up the key's limit.</summary>
    [Fact]
    public async Task Requests_with_a_bad_signature_do_not_lock_the_device_out()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var attacker = new TestDevice();

        for (var i = 0; i < DeviceRateLimits.TokenPerKeyPerMinute + 5; i++)
        {
            using var forged = await device.TokenAsync(client, (id, nonce) =>
                Base64Url.EncodeToString(attacker.SignBytes(TestDevice.Message(id, nonce, device.Fingerprint))));
            Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        }

        using var response = await device.TokenAsync(client);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Review fix: the anonymous endpoints ignore a bearer token, even a valid one of another organization.</summary>
    [Fact]
    public async Task A_bearer_token_on_the_anonymous_endpoints_is_ignored()
    {
        var tenantA = await postgres.TenantAsync();
        var tenantB = await postgres.TenantAsync();
        var deviceA = new TestDevice();
        var deviceB = new TestDevice();
        var (rowA, _) = await deviceA.ClaimAsync(postgres, tenantA.Organization.Id);
        await deviceB.ClaimAsync(postgres, tenantB.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using (var issuedB = await deviceB.TokenAsync(client))
        {
            var tokenB = (await issuedB.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);
        }

        using var tokenA = await deviceA.TokenAsync(client);
        Assert.Equal(HttpStatusCode.OK, tokenA.StatusCode);
        Assert.Equal(rowA.Id, (await tokenA.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("deviceId").GetGuid());

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        using var paired = await new TestDevice().PairAsync(client);
        Assert.Equal(HttpStatusCode.Created, paired.StatusCode);
    }

    /// <summary>Review fix: a failed audit save keeps the 403 and leaves the window open for the next attempt.</summary>
    [Fact]
    public async Task A_failed_token_denied_audit_still_answers_403_and_is_retried()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        var (row, _) = await device.ClaimAsync(postgres, tenant.Organization.Id, CredentialStatus.Revoked);
        var failOnce = new FailAuditOnce("device.token_denied");
        await using var app = await TestApi.StartAsync(
            MapProbe,
            connectionString: postgres.AppConnectionString,
            configure: b => b.Services.ConfigureDbContext<SignoraDbContext>(o => o.AddInterceptors(failOnce)));
        using var client = app.GetTestClient();

        using (var first = await device.TokenAsync(client))
        {
            Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
            Assert.Equal("device_revoked", await ProblemCodeAsync(first));
        }

        Assert.True(failOnce.Failed);
        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            Assert.Empty(await db.AuditLog.Where(a => a.Action == "device.token_denied" && a.TargetId == row.Id).ToListAsync(Ct));
        }

        using (var second = await device.TokenAsync(client))
        {
            Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        }

        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            Assert.Single(await db.AuditLog.Where(a => a.Action == "device.token_denied" && a.TargetId == row.Id).ToListAsync(Ct));
        }
    }

    /// <summary>
    /// Review fix: PruneAuthArtifacts may delete a challenge the moment it is consumed. The endpoint
    /// has read the nonce by then, so the exchange still succeeds.
    /// </summary>
    [Fact]
    public async Task A_challenge_pruned_right_after_it_is_consumed_still_works()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id);
        var prune = new PruneAfterConsume(postgres.AppConnectionString);
        await using var app = await TestApi.StartAsync(
            MapProbe,
            connectionString: postgres.AppConnectionString,
            configure: b => b.Services.ConfigureDbContext<SignoraDbContext>(o => o.AddInterceptors(prune)));
        using var client = app.GetTestClient();

        using var response = await device.TokenAsync(client);

        Assert.True(prune.Pruned);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Makes the first save that adds an audit row with <paramref name="action"/> fail.</summary>
    private sealed class FailAuditOnce(string action) : SaveChangesInterceptor
    {
        public bool Failed { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var adding = eventData.Context!.ChangeTracker.Entries<Core.Audit.AuditLog>()
                .Any(e => e.State == EntityState.Added && e.Entity.Action == action);
            if (adding && !Failed)
            {
                Failed = true;
                throw new DbUpdateException("Simulated failure.");
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Deletes consumed challenges, as PruneAuthArtifacts does, right after the consuming UPDATE.</summary>
    private sealed class PruneAfterConsume(string connectionString) : DbCommandInterceptor
    {
        public bool Pruned { get; private set; }

        public override async ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE device_auth_challenge", StringComparison.Ordinal))
            {
                await using var connection = new Npgsql.NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var delete = new Npgsql.NpgsqlCommand("DELETE FROM device_auth_challenge WHERE consumed_at IS NOT NULL", connection);
                await delete.ExecuteNonQueryAsync(cancellationToken);
                Pruned = true;
            }

            return result;
        }
    }

    private static Task<HttpResponseMessage> ProbeAsync(HttpClient client, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, TestApi.DeviceHost + "/device/v1/probe");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request, Ct);
    }

    private async Task ExpirePairingsAsync(TestDevice device)
    {
        await using var db = postgres.CreateContext();
        await db.DevicePairings.Where(p => p.KeyFingerprint == device.Fingerprint)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct);
    }
}
