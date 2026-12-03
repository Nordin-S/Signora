using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Api.Tests.Devices;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Releases;
using Signora.Testing;

namespace Signora.Api.Tests.Releases;

/// <summary>
/// Player releases (api-spec.md §4.7, §8.2, §8.7), against PostgreSQL and Garage. Each test has its own
/// database: the current release is global, so tests that publish must not share one. Threats REL-1
/// (the server only stores a signature made elsewhere) and REL-4 (accepted R3) of security.md; #22
/// (platform events are audited without an organization).
/// </summary>
public sealed class PlayerReleaseTests(PostgresFixture postgres, GarageFixture garage) : IClassFixture<GarageFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Path = "/api/v1/system/player-releases";

    [Fact]
    public async Task A_platform_admin_creates_a_release_and_gets_a_presigned_PUT_and_an_audit_row_without_organization()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var bundle = Bundle("1.2.0");

        using var response = await world.PostAsync(Path, bundle.Request());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(response.Headers.ETag);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var release = body.GetProperty("release");
        Assert.Equal("1.2.0", release.GetProperty("version").GetString());
        Assert.Equal("uploaded", release.GetProperty("status").GetString());
        Assert.Equal(bundle.Sha256, release.GetProperty("sha256").GetString());
        Assert.Equal(JsonValueKind.Null, release.GetProperty("publishedAt").ValueKind);
        var upload = body.GetProperty("upload");
        Assert.Equal("PUT", upload.GetProperty("method").GetString());
        Assert.Equal("application/zstd", upload.GetProperty("headers").GetProperty("Content-Type").GetString());
        var url = new Uri(upload.GetProperty("url").GetString()!);
        Assert.Contains("/signora-player-1.2.0-linux-aarch64.tar.zst", url.AbsolutePath, StringComparison.Ordinal);
        Assert.Matches("X-Amz-Expires=(3599|3600)(&|$)", url.Query);

        // The URL is a credential: the audit row names the version, never the URL.
        await using var admin = world.Db(platformAdmin: true);
        var audit = await admin.AuditLog.SingleAsync(a => a.Action == "release.created", Ct);
        Assert.Null(audit.OrganizationId);
        Assert.Equal(world.UserId, audit.ActorUserId);
        Assert.Equal("player_release", audit.TargetType);
        Assert.DoesNotContain("X-Amz", audit.Details, StringComparison.Ordinal);
        await using var member = world.Db(platformAdmin: false);
        Assert.Empty(await member.AuditLog.Where(a => a.Action.StartsWith("release.")).ToListAsync(Ct));

        using var list = await world.GetAsync(Path);
        var items = (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items");
        Assert.Equal(["1.2.0"], items.EnumerateArray().Select(i => i.GetProperty("version").GetString()));
    }

    [Theory]
    [InlineData("GET", Path)]
    [InlineData("POST", Path)]
    [InlineData("POST", Path + "/0193a000-0000-7000-8000-000000000000/publish")]
    [InlineData("DELETE", Path + "/0193a000-0000-7000-8000-000000000000")]
    public async Task Anyone_who_is_not_a_platform_admin_gets_403_whatever_their_role(string method, string path)
    {
        await using var world = await World.StartAsync(postgres, garage);

        using var request = new HttpRequestMessage(new HttpMethod(method), TestApi.AppHost + path);
        world.SignIn(request, platformAdmin: false);
        if (method != "GET")
        {
            request.Content = JsonContent.Create(Bundle("1.0.0").Request());
            world.AddAntiforgery(request);
        }

        using var response = await world.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = world.Db(platformAdmin: true);
        Assert.False(await db.PlayerReleases.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_version_that_exists_is_409_and_a_release_needs_valid_fields()
    {
        await using var world = await World.StartAsync(postgres, garage);
        (await world.PostAsync(Path, Bundle("1.0.0").Request())).Dispose();

        using var duplicate = await world.PostAsync(Path, Bundle("1.0.0").Request());

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("version_exists", (await duplicate.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());

        var good = Bundle("1.0.1");
        using var bad = await world.PostAsync(Path, new
        {
            version = "1.0.1\n",
            sha256 = good.Sha256.ToUpperInvariant(),
            sizeBytes = 0,
            signature = Convert.ToBase64String(new byte[63]),
            signingKeyId = "../etc/passwd",
            notes = "bad\0note",
        });

        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var errors = (await bad.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.Equal(
            ["notes", "sha256", "signature", "signingKeyId", "sizeBytes", "version"],
            errors.EnumerateObject().Select(p => p.Name).Order());
        await using var db = world.Db(platformAdmin: true);
        Assert.Equal(["1.0.0"], await db.PlayerReleases.Select(r => r.Version).ToListAsync(Ct));
    }

    [Fact]
    public async Task Publish_needs_the_uploaded_object_with_the_declared_size()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var bundle = Bundle("2.0.0");
        var id = await world.CreateAsync(bundle);

        using var missing = await world.PostAsync($"{Path}/{id}/publish");
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal("upload_incomplete", (await missing.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());

        await world.UploadAsync(await world.KeyOfAsync(id), bundle.Bytes[..^1]);
        using var shorter = await world.PostAsync($"{Path}/{id}/publish");
        Assert.Equal(HttpStatusCode.Conflict, shorter.StatusCode);

        await using (var db = world.Db(platformAdmin: true))
        {
            Assert.Equal(PlayerReleaseStatus.Uploaded, (await db.PlayerReleases.SingleAsync(Ct)).Status);
            Assert.Empty(await db.AuditLog.Where(a => a.Action == "release.published").ToListAsync(Ct));
        }

        using var unknown = await world.PostAsync($"{Path}/{Guid.CreateVersion7()}/publish");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Publish_answers_503_storage_unavailable_when_the_store_cannot_be_reached_and_changes_nothing()
    {
        // Nothing listens on port 1: the HEAD fails to connect. Creating the release only presigns.
        await using var world = await World.StartAsync(postgres, garage, storageUrl: "http://127.0.0.1:1");
        var id = await world.CreateAsync(Bundle("2.1.0"));

        using var response = await world.PostAsync($"{Path}/{id}/publish");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("storage_unavailable", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        await using var db = world.Db(platformAdmin: true);
        Assert.Equal(PlayerReleaseStatus.Uploaded, (await db.PlayerReleases.SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task Publishing_makes_the_release_current_audits_it_without_organization_and_retires_the_previous_one()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var first = Bundle("1.0.0");
        var second = Bundle("1.1.0");
        var firstId = await world.CreateAsync(first, upload: true);
        var secondId = await world.CreateAsync(second, upload: true);

        using var published = await world.PostAsync($"{Path}/{firstId}/publish");
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.NotNull(published.Headers.ETag);
        var body = await published.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("current", body.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("publishedAt").ValueKind);

        using var again = await world.PostAsync($"{Path}/{firstId}/publish");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("already_current", (await again.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());

        (await world.PostAsync($"{Path}/{secondId}/publish")).Dispose();
        Assert.Equal(
            new Dictionary<string, string> { ["1.0.0"] = "retired", ["1.1.0"] = "current" },
            await world.StatusesAsync());

        // A rollback is a publish of a retired release.
        using var rollback = await world.PostAsync($"{Path}/{firstId}/publish");
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);
        Assert.Equal(
            new Dictionary<string, string> { ["1.0.0"] = "current", ["1.1.0"] = "retired" },
            await world.StatusesAsync());

        await using var admin = world.Db(platformAdmin: true);
        var audits = await admin.AuditLog.Where(a => a.Action == "release.published").OrderBy(a => a.Id).ToListAsync(Ct);
        Assert.Equal(3, audits.Count);
        Assert.All(audits, a => Assert.Null(a.OrganizationId));
        using var details = JsonDocument.Parse(audits[1].Details);
        Assert.Equal("1.0.0", details.RootElement.GetProperty("previousVersion").GetString());
        await using var member = world.Db(platformAdmin: false);
        Assert.Empty(await member.AuditLog.Where(a => a.Action.StartsWith("release.")).ToListAsync(Ct));
    }

    [Fact]
    public async Task An_unpublished_release_is_deleted_with_its_object_and_the_version_can_be_added_again()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var bundle = Bundle("5.0.0");
        var id = await world.CreateAsync(bundle, upload: true);
        var key = await world.KeyOfAsync(id);
        Assert.Equal($"releases/{id}/signora-player-5.0.0-linux-aarch64.tar.zst", key);

        using var stale = await world.DeleteAsync($"{Path}/{id}", ifMatch: "\"1\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(bundle.Bytes.Length, await garage.Storage.GetSizeAsync(key, Ct));

        using var deleted = await world.DeleteAsync($"{Path}/{id}");

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Null(await garage.Storage.GetSizeAsync(key, Ct));
        Assert.Empty(await world.StatusesAsync());
        await using (var admin = world.Db(platformAdmin: true))
        {
            var audit = await admin.AuditLog.SingleAsync(a => a.Action == "release.deleted", Ct);
            Assert.Null(audit.OrganizationId);
            Assert.Equal("player_release", audit.TargetType);
        }

        using var again = await world.DeleteAsync($"{Path}/{id}");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        using var recreated = await world.PostAsync(Path, bundle.Request());
        Assert.Equal(HttpStatusCode.Created, recreated.StatusCode);
        // The new release has its own key: the old one's presigned PUT cannot touch its bundle.
        var newId = (await recreated.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("release").GetProperty("id").GetGuid();
        Assert.NotEqual(key, await world.KeyOfAsync(newId));
    }

    [Fact]
    public async Task A_release_whose_object_is_missing_is_deleted_and_a_published_one_is_409()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var failed = await world.CreateAsync(Bundle("6.0.0"));
        var live = await world.CreateAsync(Bundle("6.0.1"), upload: true);
        var old = await world.CreateAsync(Bundle("6.0.2"), upload: true);
        (await world.PostAsync($"{Path}/{old}/publish")).Dispose();
        (await world.PostAsync($"{Path}/{live}/publish")).Dispose();

        using var missingObject = await world.DeleteAsync($"{Path}/{failed}");
        Assert.Equal(HttpStatusCode.NoContent, missingObject.StatusCode);

        foreach (var id in new[] { live, old })
        {
            using var refused = await world.DeleteAsync($"{Path}/{id}");
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("not_deletable", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        }

        Assert.Equal(
            new Dictionary<string, string> { ["6.0.1"] = "current", ["6.0.2"] = "retired" },
            await world.StatusesAsync());
    }

    [Fact]
    public async Task Concurrent_publishes_leave_exactly_one_current_release()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var ids = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add(await world.CreateAsync(Bundle($"3.0.{i}"), upload: true));
        }

        var responses = await Task.WhenAll(ids.Select(id => world.PostAsync($"{Path}/{id}/publish")));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var statuses = await world.StatusesAsync();
        Assert.Equal(1, statuses.Values.Count(s => s == "current"));
        Assert.Equal(3, statuses.Values.Count(s => s == "retired"));
    }

    [Fact]
    public async Task The_database_allows_one_current_release_only()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var first = await world.CreateAsync(Bundle("4.0.0"));
        var second = await world.CreateAsync(Bundle("4.0.1"));

        await using var db = world.Db(platformAdmin: true);
        await db.PlayerReleases.Where(r => r.Id == first).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, PlayerReleaseStatus.Current), Ct);
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            db.PlayerReleases.Where(r => r.Id == second).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, PlayerReleaseStatus.Current), Ct));

        Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.Equal("player_release_current_key", error.ConstraintName);
    }

    [Fact]
    public async Task A_device_gets_204_without_a_current_release_and_a_15_minute_URL_with_one()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var token = await world.PairedDeviceAsync();

        using var none = await world.DeviceGetAsync(token, "/device/v1/release");
        Assert.Equal(HttpStatusCode.NoContent, none.StatusCode);
        using var checkInBefore = await world.CheckInAsync(token);
        Assert.Equal(JsonValueKind.Null, (await checkInBefore.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("release").ValueKind);

        var bundle = Bundle("1.3.0");
        var id = await world.CreateAsync(bundle, upload: true);
        (await world.PostAsync($"{Path}/{id}/publish")).Dispose();

        using var response = await world.DeviceGetAsync(token, "/device/v1/release");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl is { NoStore: true, NoTransform: true });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("1.3.0", body.GetProperty("version").GetString());
        Assert.Equal(bundle.Sha256, body.GetProperty("sha256").GetString());
        Assert.Equal(bundle.Bytes.Length, body.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(bundle.Signature, body.GetProperty("signature").GetString());
        Assert.Equal("release-test", body.GetProperty("signingKeyId").GetString());
        var url = new Uri(body.GetProperty("url").GetString()!);
        Assert.Matches("X-Amz-Expires=(899|900)(&|$)", url.Query);
        Assert.InRange(body.GetProperty("urlExpiresAt").GetDateTimeOffset() - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        using var http = new HttpClient();
        Assert.Equal(bundle.Bytes, await http.GetByteArrayAsync(url, Ct));

        using var checkIn = await world.CheckInAsync(token);
        var release = (await checkIn.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("release");
        Assert.Equal("1.3.0", release.GetProperty("version").GetString());

        // The device API takes device tokens only.
        using var anonymous = await world.Client.GetAsync(TestApi.DeviceHost + "/device/v1/release", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    private static TestBundle Bundle(string version) => new(version);

    /// <summary>A bundle as the release machine's <c>release.json</c> describes it; the signature is not checked by the server.</summary>
    private sealed class TestBundle
    {
        public TestBundle(string version)
        {
            Version = version;
            Bytes = Encoding.UTF8.GetBytes($"bundle {version} {Guid.NewGuid()}");
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(Bytes));
            Signature = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        }

        public string Version { get; }
        public byte[] Bytes { get; }
        public string Sha256 { get; }
        public string Signature { get; }

        public object Request() => new
        {
            version = Version,
            sha256 = Sha256,
            sizeBytes = Bytes.Length,
            signature = Signature,
            signingKeyId = "release-test",
            notes = "First line\nSecond line",
        };
    }

    private sealed class World(WebApplication app, GarageFixture garage, string connectionString, SeededTenant tenant)
        : IAsyncDisposable
    {
        public HttpClient Client { get; } = app.GetTestClient();

        public Guid UserId => tenant.User.Id;

        public static async Task<World> StartAsync(PostgresFixture postgres, GarageFixture garage, string? storageUrl = null)
        {
            var connectionString = await postgres.CreateDatabaseAsync();
            var organization = new Organization { Name = "Platform " + Guid.CreateVersion7().ToString("N")[^8..] };
            var user = new AppUser { Email = $"admin-{Guid.CreateVersion7():N}@example.com", IsPlatformAdmin = true };
            await using (var db = PostgresFixture.CreateContext(connectionString, null))
            {
                db.AddRange(organization, user);
                await db.SaveChangesAsync(Ct);
            }

            var membership = new Membership { UserId = user.Id, Role = Role.Owner };
            await using (var db = PostgresFixture.CreateContext(connectionString, organization.Id))
            {
                db.Memberships.Add(membership);
                await db.SaveChangesAsync(Ct);
            }

            var app = await TestApi.StartAsync(
                connectionString: connectionString,
                testAuth: true,
                configure: builder =>
                {
                    foreach (var (key, value) in garage.Settings())
                    {
                        builder.Configuration[key] = value;
                    }

                    if (storageUrl is not null)
                    {
                        builder.Configuration["Storage:ServiceUrl"] = storageUrl;
                    }
                });
            return new World(app, garage, connectionString, new SeededTenant(organization, user, membership));
        }

        public SignoraDbContext Db(bool platformAdmin) =>
            PostgresFixture.CreateContext(connectionString, tenant.Organization.Id, isPlatformAdmin: platformAdmin);

        public void SignIn(HttpRequestMessage request, bool platformAdmin = true)
        {
            TestAuth.SignIn(request.Headers, tenant.User.Id, tenant.Organization.Id);
            if (platformAdmin)
            {
                request.Headers.Add(TestAuth.PlatformAdminHeader, "true");
            }
        }

        public void AddAntiforgery(HttpRequestMessage request) => TestAuth.AddAntiforgery(request, app, tenant.User.Id);

        public Task<HttpResponseMessage> GetAsync(string path)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, TestApi.AppHost + path);
            SignIn(request);
            return Client.SendAsync(request, Ct);
        }

        public Task<HttpResponseMessage> PostAsync(string path, object? body = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, TestApi.AppHost + path);
            SignIn(request);
            AddAntiforgery(request);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            return Client.SendAsync(request, Ct);
        }

        public Task<HttpResponseMessage> DeleteAsync(string path, string? ifMatch = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, TestApi.AppHost + path);
            SignIn(request);
            AddAntiforgery(request);
            if (ifMatch is not null)
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }

            return Client.SendAsync(request, Ct);
        }

        /// <summary>Creates the release; <paramref name="upload"/> also puts the bundle in the store.</summary>
        public async Task<Guid> CreateAsync(TestBundle bundle, bool upload = false)
        {
            using var response = await PostAsync(Path, bundle.Request());
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("release").GetProperty("id").GetGuid();
            if (upload)
            {
                await UploadAsync(await KeyOfAsync(id), bundle.Bytes);
            }

            return id;
        }

        public async Task<string> KeyOfAsync(Guid id)
        {
            await using var db = Db(platformAdmin: true);
            return await db.PlayerReleases.AsNoTracking().Where(r => r.Id == id).Select(r => r.StorageKey).SingleAsync(Ct);
        }

        public async Task UploadAsync(string key, byte[] bytes)
        {
            var path = System.IO.Path.GetTempFileName();
            try
            {
                await File.WriteAllBytesAsync(path, bytes, Ct);
                await garage.Storage.UploadAsync(key, path, "application/zstd", Ct);
            }
            finally
            {
                File.Delete(path);
            }
        }

        public async Task<Dictionary<string, string>> StatusesAsync()
        {
            await using var db = Db(platformAdmin: true);
            return (await db.PlayerReleases.AsNoTracking().ToListAsync(Ct))
                .ToDictionary(r => r.Version, r => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(r.Status.ToString()));
        }

        public async Task<string> PairedDeviceAsync()
        {
            var player = new TestDevice();
            var device = new Device { Name = "Screen", ActivatedAt = DateTimeOffset.UtcNow };
            var credential = new DeviceCredential
            {
                DeviceId = device.Id,
                PublicKey = player.PublicKey,
                KeyFingerprint = player.Fingerprint,
                Status = CredentialStatus.Active,
            };
            await using (var db = Db(platformAdmin: false))
            {
                db.AddRange(device, credential);
                await db.SaveChangesAsync(Ct);
            }

            using var issued = await player.TokenAsync(Client);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            return (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;
        }

        public Task<HttpResponseMessage> DeviceGetAsync(string token, string path)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, TestApi.DeviceHost + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request, Ct);
        }

        public Task<HttpResponseMessage> CheckInAsync(string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, TestApi.DeviceHost + "/device/v1/check-in")
            {
                Content = JsonContent.Create(new { playerVersion = "1.0.0", status = "idle" }),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }
}
