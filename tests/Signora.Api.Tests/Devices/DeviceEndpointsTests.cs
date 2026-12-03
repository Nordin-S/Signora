using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Api.Devices;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>api-spec.md §4.2: devices in the management API.</summary>
public sealed class DeviceEndpointsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Create, read, update

    [Fact]
    public async Task An_admin_creates_a_pending_device()
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Post, "/devices", new
        {
            name = "  Entrance TV ",
            location = "Stockholm Office",
            rotation = 90,
            resolutionOverride = new { width = 1280, height = 720 },
            defaultFit = "cover",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var device = await ReadAsync(response);
        Assert.Equal($"/api/v1/devices/{device.GetProperty("id").GetGuid()}", response.Headers.Location?.ToString());
        Assert.Equal("Entrance TV", device.GetProperty("name").GetString());
        Assert.Equal("pending", device.GetProperty("status").GetString());
        var display = device.GetProperty("display");
        Assert.Equal(90, display.GetProperty("rotation").GetInt32());
        Assert.Equal("cover", display.GetProperty("defaultFit").GetString());
        Assert.Equal(1280, display.GetProperty("effective").GetProperty("width").GetInt32());
        Assert.Equal(JsonValueKind.Null, device.GetProperty("reported").ValueKind);

        await using var db = api.Db();
        var row = await db.Devices.SingleAsync(d => d.Id == device.GetProperty("id").GetGuid(), Ct);
        Assert.Equal(api.Tenant.User.Id, row.CreatedBy);
        Assert.Equal(["device.created"], await db.AuditLog.Where(a => a.TargetId == row.Id).Select(a => a.Action).ToListAsync(Ct));
    }

    [Theory]
    [InlineData("""{"name": ""}""", "name")]
    [InlineData("""{"location": "x"}""", "name")]
    [InlineData("""{"name": "TV", "rotation": 45}""", "rotation")]
    [InlineData("""{"name": "TV", "resolutionOverride": {"width": 100, "height": 720}}""", "resolutionOverride")]
    [InlineData("""{"name": "TV", "location": "LOCATION"}""", "location")]
    [InlineData("""{"name": "TV\u0000"}""", "name")]
    [InlineData("""{"name": "T\u0007V"}""", "name")]
    [InlineData("""{"name": "TV", "location": "Lobby\u0000"}""", "location")]
    public async Task Invalid_devices_are_400(string body, string field)
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Post, "/devices", Json(body.Replace("LOCATION", new string('x', 201), StringComparison.Ordinal)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("validation_failed", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task Names_and_locations_count_code_points_not_utf16_units()
    {
        await using var api = await Api.StartAsync(postgres);
        var name = string.Concat(Enumerable.Repeat("\U0001F600", 100));
        var location = string.Concat(Enumerable.Repeat("\U0001F600", 200));

        using var ok = await api.SendAsync(HttpMethod.Post, "/devices", new { name, location });
        using var tooLong = await api.SendAsync(HttpMethod.Post, "/devices", new { name = name + "\U0001F600" });
        using var locationTooLong = await api.SendAsync(HttpMethod.Post, "/devices", new { name = "TV", location = location + "\U0001F600" });

        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var created = await ReadAsync(ok);
        Assert.Equal(name, created.GetProperty("name").GetString());
        Assert.Equal(location, created.GetProperty("location").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, locationTooLong.StatusCode);
        Assert.True((await ReadAsync(locationTooLong)).GetProperty("errors").TryGetProperty("location", out _));
    }

    [Theory]
    [InlineData("?q=TV%0A")]
    [InlineData("?q=%0A")]
    [InlineData("?location=Lobby%0A")]
    public async Task Surrounding_whitespace_in_filters_is_trimmed_not_rejected(string query)
    {
        await using var api = await Api.StartAsync(postgres);
        await api.CreateAsync(new { name = "TV", location = "Lobby" });

        using var response = await api.SendAsync(HttpMethod.Get, "/devices" + query);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single((await ReadAsync(response)).GetProperty("items").EnumerateArray());
    }

    [Theory]
    [InlineData("""{"name": "TV\u0000"}""", "name")]
    [InlineData("""{"location": "Lobby\u0000"}""", "location")]
    [InlineData("""{"name": "T\u0007V"}""", "name")]
    public async Task Patch_with_control_characters_is_400(string body, string field)
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.CreateAsync(new { name = "TV" });

        using var response = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", Json(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadAsync(response)).GetProperty("errors").TryGetProperty(field, out _));
    }

    [Theory]
    [InlineData("""{"name": "TV\u0000"}""", "name")]
    [InlineData("""{"name": "TV", "location": "Lobby\u0000"}""", "location")]
    public async Task A_claim_with_control_characters_is_400_and_keeps_the_code(string body, string field)
    {
        await using var api = await Api.StartAsync(postgres);
        var pairing = await postgres.PairingAsync();

        using var response = await api.SendAsync(HttpMethod.Post, "/devices/claim", Json(body.Replace("{", $$"""{"code": "{{pairing.Code}}", """, StringComparison.Ordinal)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadAsync(response)).GetProperty("errors").TryGetProperty(field, out _));
        await using var db = api.Db();
        Assert.Null((await db.DevicePairings.SingleAsync(p => p.Id == pairing.Id, Ct)).ClaimedAt);
    }

    /// <summary>Enums are names only (api-spec.md §2): an integer would reach the database's CHECK.</summary>
    [Fact]
    public async Task A_numeric_default_fit_is_400()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.CreateAsync(new { name = "TV" });

        using var create = await api.SendAsync(HttpMethod.Post, "/devices", Json("""{"name": "TV", "defaultFit": 7}"""));
        using var patch = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", Json("""{"defaultFit": 1}"""));

        foreach (var response in new[] { create, patch })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("validation_failed", (await ReadAsync(response)).GetProperty("code").GetString());
        }
    }

    [Theory]
    [InlineData(Role.Viewer)]
    [InlineData(Role.Editor)]
    public async Task Below_admin_devices_are_read_only(Role role)
    {
        await using var api = await Api.StartAsync(postgres, role);
        var (device, _) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);
        var pairing = await postgres.PairingAsync();

        using (var list = await api.SendAsync(HttpMethod.Get, "/devices"))
        using (var get = await api.SendAsync(HttpMethod.Get, $"/devices/{device.Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        }

        using var create = await api.SendAsync(HttpMethod.Post, "/devices", new { name = "TV" });
        using var update = await api.SendAsync(HttpMethod.Patch, $"/devices/{device.Id}", new { name = "TV" });
        using var claim = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = pairing.Code, name = "TV" });
        using var revoke = await api.SendAsync(HttpMethod.Post, $"/devices/{device.Id}/revoke");
        Assert.All([create, update, claim, revoke], r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
    }

    [Fact]
    public async Task The_detail_has_an_etag_and_the_reported_state()
    {
        await using var api = await Api.StartAsync(postgres);
        var (device, _) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);
        await using (var db = api.Db())
        {
            db.DeviceStates.Add(new DeviceState
            {
                DeviceId = device.Id,
                LastSeenAt = DateTimeOffset.UtcNow,
                PlayerStatus = PlayerStatus.Playing,
                PlayerVersion = "1.0.0",
                ActiveManifestHash = new string('a', 64),
                ThrottledFlags = 0x50000,
                DisplayConnected = true,
                DisplayWidth = 3840,
                DisplayHeight = 2160,
                Inventory = """{"model": "Raspberry Pi 4 Model B", "edid": {"manufacturer": "SAM"}, "modes": ["3840x2160@60"]}""",
                UpdateState = """{"pendingVersion": "1.1.0", "failedVersion": null, "failedAt": null}""",
            });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, $"/devices/{device.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("^\"[0-9]+\"$", response.Headers.ETag?.Tag);
        var body = await ReadAsync(response);
        Assert.Equal("online", body.GetProperty("status").GetString());
        Assert.Equal("playing", body.GetProperty("reported").GetProperty("playerStatus").GetString());
        Assert.Equal("sha256:" + new string('a', 64), body.GetProperty("reported").GetProperty("manifestHash").GetString());
        // Only "has happened since boot" bits: not throttled now.
        Assert.False(body.GetProperty("health").GetProperty("throttled").GetBoolean());
        Assert.Equal(3840, body.GetProperty("display").GetProperty("detected").GetProperty("width").GetInt32());
        // A 4K TV is driven at 1080p (sync-protocol.md §6.3).
        Assert.Equal(1920, body.GetProperty("display").GetProperty("effective").GetProperty("width").GetInt32());
        Assert.Equal("SAM", body.GetProperty("inventory").GetProperty("edid").GetProperty("manufacturer").GetString());
        Assert.Equal("1.1.0", body.GetProperty("player").GetProperty("updateState").GetProperty("pendingVersion").GetString());
    }

    [Fact]
    public async Task An_unknown_device_is_404()
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Get, $"/devices/{Guid.CreateVersion7()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Patch_changes_only_the_fields_sent_and_audits_them()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.CreateAsync(new { name = "TV", location = "Lobby", rotation = 90, defaultFit = "cover" });

        using var response = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { name = "Lobby TV", location = (string?)null });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("Lobby TV", body.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("location").ValueKind);
        Assert.Equal(90, body.GetProperty("display").GetProperty("rotation").GetInt32());
        Assert.Equal("cover", body.GetProperty("display").GetProperty("defaultFit").GetString());

        await using var db = api.Db();
        var audit = await db.AuditLog.SingleAsync(a => a.TargetId == device && a.Action == "device.updated", Ct);
        var changes = JsonDocument.Parse(audit.Details).RootElement.GetProperty("changes");
        Assert.Equal(["location", "name"], changes.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("Lobby", changes.GetProperty("location").GetProperty("old").GetString());
    }

    [Fact]
    public async Task Patch_honors_if_match()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.CreateAsync(new { name = "TV" });
        using var get = await api.SendAsync(HttpMethod.Get, $"/devices/{device}");
        var etag = get.Headers.ETag!.Tag;

        using var first = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { name = "One" }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var stale = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { name = "Two" }, r => r.Headers.IfMatch.ParseAdd(etag));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotEqual(etag, first.Headers.ETag?.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("precondition_failed", (await ReadAsync(stale)).GetProperty("code").GetString());
        await using var db = api.Db();
        Assert.Equal("One", await db.Devices.Where(d => d.Id == device).Select(d => d.Name).SingleAsync(Ct));
    }

    /// <summary>Cloudflare weakens the ETag when it compresses a response; the tag still matches.</summary>
    [Fact]
    public async Task Patch_accepts_a_weakened_etag()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.CreateAsync(new { name = "TV" });
        using var get = await api.SendAsync(HttpMethod.Get, $"/devices/{device}");
        var weak = "W/" + get.Headers.ETag!.Tag;

        using var response = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { name = "One" }, r => r.Headers.TryAddWithoutValidation("If-Match", weak));
        using var stale = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { name = "Two" }, r => r.Headers.TryAddWithoutValidation("If-Match", weak));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
    }

    // ---- List

    [Fact]
    public async Task The_list_leaves_out_revoked_devices_unless_asked()
    {
        await using var api = await Api.StartAsync(postgres);
        var pending = await api.CreateAsync(new { name = "A pending" });
        var (paired, _) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);
        var revoked = await api.CreateAsync(new { name = "C revoked" });
        using (var revoke = await api.SendAsync(HttpMethod.Post, $"/devices/{revoked}/revoke"))
        {
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        }

        Assert.Equal([pending, paired.Id], await api.ListIdsAsync(""));
        Assert.Equal([revoked], await api.ListIdsAsync("?status=revoked"));
        Assert.Equal([pending, revoked], await api.ListIdsAsync("?status=pending,revoked"));
        Assert.Equal([pending, paired.Id], await api.ListIdsAsync("?status=pending&status=offline"));
    }

    [Fact]
    public async Task The_list_searches_name_and_location_and_filters_by_location()
    {
        await using var api = await Api.StartAsync(postgres);
        var lobby = await api.CreateAsync(new { name = "Lobby TV", location = "Stockholm" });
        var cafe = await api.CreateAsync(new { name = "Café 100% TV", location = "Göteborg" });
        var bar = await api.CreateAsync(new { name = "Bar", location = "Stockholm City" });

        Assert.Equal([bar, lobby], await api.ListIdsAsync("?q=STOCKHOLM"));
        Assert.Equal([cafe], await api.ListIdsAsync("?q=100%25"));
        Assert.Empty(await api.ListIdsAsync("?q=_"));
        Assert.Equal([lobby], await api.ListIdsAsync("?location=Stockholm"));
        Assert.Equal([lobby], await api.ListIdsAsync("?location=%20Stockholm%20"));
        Assert.Equal([bar, cafe, lobby], await api.ListIdsAsync("?location=&q=%20"));
    }

    [Fact]
    public async Task The_list_pages_with_a_cursor()
    {
        await using var api = await Api.StartAsync(postgres);
        var ids = new List<Guid>();
        foreach (var name in new[] { "B", "A", "C", "B", "D" })
        {
            ids.Add(await api.CreateAsync(new { name }));
        }

        var expected = new[] { ids[1], ids[0], ids[3], ids[2], ids[4] };
        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            using var response = await api.SendAsync(HttpMethod.Get, "/devices?limit=2" + (cursor is null ? "" : "&cursor=" + cursor));
            var page = await ReadAsync(response);
            var items = page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
            Assert.InRange(items.Count, 1, 2);
            seen.AddRange(items);
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(expected, seen);
    }

    [Theory]
    [InlineData("?status=broken", "status")]
    [InlineData("?status=1", "status")]
    [InlineData("?limit=0", "limit")]
    [InlineData("?limit=201", "limit")]
    [InlineData("?cursor=nope", "cursor")]
    [InlineData("?q=a%00b", "q")]
    [InlineData("?q=a%07b", "q")]
    [InlineData("?location=a%00b", "location")]
    public async Task Bad_list_parameters_are_400(string query, string field)
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Get, "/devices" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadAsync(response)).GetProperty("errors").TryGetProperty(field, out _));
    }

    // ---- Claim

    [Fact]
    public async Task A_claim_creates_a_device_and_binds_the_key()
    {
        await using var api = await Api.StartAsync(postgres);
        var pairing = await postgres.PairingAsync();
        var sameKey = await postgres.PairingAsync(pairing.PublicKey);
        // Typed by hand: lower case, a dash, and O/I/L for 0/1.
        var typed = pairing.Code.ToLowerInvariant().Insert(4, "-").Replace('0', 'o').Replace('1', 'l');

        using var response = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = typed, name = "Entrance TV", location = "Lobby", rotation = 0 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await ReadAsync(response);
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal("offline", body.GetProperty("status").GetString());
        Assert.Equal("Lobby", body.GetProperty("location").GetString());

        await using var db = api.Db();
        var credential = await db.DeviceCredentials.SingleAsync(c => c.DeviceId == id, Ct);
        Assert.Equal(CredentialStatus.Active, credential.Status);
        Assert.Equal(pairing.PublicKey, credential.PublicKey);
        Assert.Equal(pairing.KeyFingerprint, credential.KeyFingerprint);
        Assert.Equal(pairing.Id, credential.PairingId);
        var claimed = await db.DevicePairings.SingleAsync(p => p.Id == pairing.Id, Ct);
        Assert.NotNull(claimed.ClaimedAt);
        Assert.Equal(api.Tenant.User.Id, claimed.ClaimedBy);
        Assert.Equal(api.Tenant.Organization.Id, claimed.OrganizationId);
        Assert.Equal(id, claimed.DeviceId);
        Assert.False(await db.DevicePairings.AnyAsync(p => p.Id == sameKey.Id, Ct));
        Assert.NotNull((await db.Devices.SingleAsync(d => d.Id == id, Ct)).ActivatedAt);
        var audit = await db.AuditLog.Where(a => a.TargetId == id).OrderBy(a => a.Action).ToListAsync(Ct);
        Assert.Equal(["device.claimed", "device.created"], audit.Select(a => a.Action));
        Assert.DoesNotContain(pairing.Code, audit[0].Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_claim_into_a_revoked_device_reactivates_it_with_the_new_key()
    {
        await using var api = await Api.StartAsync(postgres);
        var (device, old) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);
        using (var revoke = await api.SendAsync(HttpMethod.Post, $"/devices/{device.Id}/revoke"))
        {
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        }

        var pairing = await postgres.PairingAsync();

        using var response = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = pairing.Code, deviceId = device.Id });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal(device.Id, body.GetProperty("id").GetGuid());
        Assert.Equal(device.Name, body.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("revokedAt").ValueKind);
        await using var db = api.Db();
        var row = await db.Devices.SingleAsync(d => d.Id == device.Id, Ct);
        Assert.Null(row.RevokedBy);
        // The first claim's time stays.
        Assert.Equal(device.ActivatedAt!.Value, row.ActivatedAt!.Value, TimeSpan.FromMilliseconds(1));
        var credentials = await db.DeviceCredentials.Where(c => c.DeviceId == device.Id).ToListAsync(Ct);
        Assert.Equal(CredentialStatus.Revoked, credentials.Single(c => c.Id == old.Id).Status);
        Assert.Equal(pairing.KeyFingerprint, credentials.Single(c => c.Status == CredentialStatus.Active).KeyFingerprint);
    }

    [Fact]
    public async Task A_claim_into_a_pending_device_activates_it()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.CreateAsync(new { name = "Prepared TV" });
        var pairing = await postgres.PairingAsync();

        using var response = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = pairing.Code, deviceId = device });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("offline", (await ReadAsync(response)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_device_with_an_active_key_cannot_be_claimed_again()
    {
        await using var api = await Api.StartAsync(postgres);
        var (device, _) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);
        var pairing = await postgres.PairingAsync();

        using var response = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = pairing.Code, deviceId = device.Id });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("device_has_credential", (await ReadAsync(response)).GetProperty("code").GetString());
        await using var db = api.Db();
        Assert.Null((await db.DevicePairings.SingleAsync(p => p.Id == pairing.Id, Ct)).ClaimedAt);
    }

    /// <summary>
    /// security.md PAIR-1 and PAIR-8: unknown, malformed, expired, claimed and revoked-key codes all
    /// get the same answer, and nothing is bound.
    /// </summary>
    [Theory]
    [InlineData("unknown")]
    [InlineData("malformed")]
    [InlineData("expired")]
    [InlineData("claimed")]
    [InlineData("revoked key")]
    [InlineData("key bound elsewhere")]
    public async Task Unclaimable_codes_are_one_404(string scenario)
    {
        await using var api = await Api.StartAsync(postgres);
        string code;
        switch (scenario)
        {
            case "unknown":
                code = Seed.PairingCode();
                break;
            case "malformed":
                code = "7KQ3-M9XU";
                break;
            case "expired":
                code = (await postgres.PairingAsync(expiresIn: TimeSpan.FromSeconds(-1))).Code;
                break;
            case "claimed":
                code = (await postgres.PairingAsync()).Code;
                using (var first = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code, name = "First" }))
                {
                    Assert.Equal(HttpStatusCode.Created, first.StatusCode);
                }

                break;
            case "revoked key":
                {
                    // The device was revoked, then started pairing again with the same key.
                    var (device, credential) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);
                    using (var revoke = await api.SendAsync(HttpMethod.Post, $"/devices/{device.Id}/revoke"))
                    {
                        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
                    }

                    code = (await postgres.PairingAsync(credential.PublicKey)).Code;
                    break;
                }

            default:
                {
                    // Bound in another organization: the key is never claimed twice.
                    var other = await postgres.TenantAsync();
                    var (_, credential) = await postgres.PairedDeviceAsync(other.Organization.Id);
                    code = (await postgres.PairingAsync(credential.PublicKey)).Code;
                    break;
                }
        }

        await using var before = api.Db();
        var credentials = await before.DeviceCredentials.CountAsync(Ct);

        using var response = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code, name = "Second" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("pairing_code_invalid", problem.GetProperty("code").GetString());
        Assert.Equal(
            "The code is unknown, expired or already used. Check the code on the screen.",
            problem.GetProperty("detail").GetString());
        await using var after = api.Db();
        Assert.Equal(credentials, await after.DeviceCredentials.CountAsync(Ct));
        Assert.False(await after.Devices.AnyAsync(d => d.Name == "Second", Ct));
    }

    [Fact]
    public async Task Concurrent_claims_of_one_code_bind_it_once()
    {
        await using var api = await Api.StartAsync(postgres);
        var pairing = await postgres.PairingAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = pairing.Code, name = $"TV {i}" })));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.Created), r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        foreach (var response in responses)
        {
            response.Dispose();
        }

        await using var db = api.Db();
        Assert.Equal(1, await db.Devices.CountAsync(Ct));
    }

    /// <summary>
    /// Two open codes for one key (the device asked for a new code before the old one expired),
    /// claimed at once: one binds the key, the other is the usual 404, never a deadlock or a 500.
    /// </summary>
    [Fact]
    public async Task Concurrent_claims_of_two_codes_for_one_key_bind_it_once()
    {
        await using var api = await Api.StartAsync(postgres);
        for (var round = 0; round < 5; round++)
        {
            var first = await postgres.PairingAsync();
            var second = await postgres.PairingAsync(first.PublicKey);

            var responses = await Task.WhenAll(
                api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = first.Code, name = "First" }),
                api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = second.Code, name = "Second" }));

            Assert.Equal(
                [HttpStatusCode.Created, HttpStatusCode.NotFound],
                responses.Select(r => r.StatusCode).Order());
            var loser = responses.Single(r => r.StatusCode == HttpStatusCode.NotFound);
            Assert.Equal("pairing_code_invalid", (await ReadAsync(loser)).GetProperty("code").GetString());
            foreach (var response in responses)
            {
                response.Dispose();
            }

            await using var db = api.Db();
            Assert.Equal(1, await db.DeviceCredentials.CountAsync(c => c.KeyFingerprint == first.KeyFingerprint, Ct));
        }
    }

    [Fact]
    public async Task A_claim_without_a_device_needs_a_name()
    {
        await using var api = await Api.StartAsync(postgres);
        var pairing = await postgres.PairingAsync();

        using var response = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = pairing.Code });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadAsync(response)).GetProperty("errors").TryGetProperty("name", out _));
    }

    /// <summary>security.md PAIR-1: claims are limited per user, 10 a minute.</summary>
    [Fact]
    public async Task Claims_are_rate_limited_per_user()
    {
        await using var api = await Api.StartAsync(postgres);
        for (var i = 0; i < ClaimRateLimit.PerMinute; i++)
        {
            using var attempt = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = Seed.PairingCode(), name = "TV" });
            Assert.Equal(HttpStatusCode.NotFound, attempt.StatusCode);
        }

        using var limited = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = Seed.PairingCode(), name = "TV" });
        var other = await postgres.TenantAsync();
        using var otherUser = await api.SendAsync(HttpMethod.Post, "/devices/claim", new { code = Seed.PairingCode(), name = "TV" }, sender: other);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("rate_limited", (await ReadAsync(limited)).GetProperty("code").GetString());
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Equal(HttpStatusCode.NotFound, otherUser.StatusCode);
    }

    // ---- Revoke

    /// <summary>
    /// security.md TOK-6, at the data level (database-schema.md §2.2): the device and its key are
    /// revoked and its tokens deleted in one transaction. Other devices keep theirs.
    /// </summary>
    [Fact]
    public async Task Revoking_a_device_revokes_its_key_and_deletes_its_tokens()
    {
        await using var api = await Api.StartAsync(postgres);
        var (device, credential) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);
        var (bystander, bystanderCredential) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);
        await using (var db = api.Db())
        {
            db.DeviceAccessTokens.AddRange(
                Token(device.Id, credential.Id),
                Token(device.Id, credential.Id),
                Token(bystander.Id, bystanderCredential.Id));
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Post, $"/devices/{device.Id}/revoke");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("revoked", body.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("revokedAt").ValueKind);

        await using var check = api.Db();
        var row = await check.Devices.SingleAsync(d => d.Id == device.Id, Ct);
        Assert.Equal(api.Tenant.User.Id, row.RevokedBy);
        var revoked = await check.DeviceCredentials.SingleAsync(c => c.Id == credential.Id, Ct);
        Assert.Equal(CredentialStatus.Revoked, revoked.Status);
        Assert.Equal(row.RevokedAt, revoked.RevokedAt);
        Assert.Equal(api.Tenant.User.Id, revoked.RevokedBy);
        Assert.False(await check.DeviceAccessTokens.AnyAsync(t => t.DeviceId == device.Id, Ct));
        Assert.Equal(1, await check.DeviceAccessTokens.CountAsync(t => t.DeviceId == bystander.Id, Ct));
        Assert.Equal(CredentialStatus.Active, (await check.DeviceCredentials.SingleAsync(c => c.Id == bystanderCredential.Id, Ct)).Status);
        Assert.Equal(["device.revoked"], await check.AuditLog.Where(a => a.TargetId == device.Id).Select(a => a.Action).ToListAsync(Ct));

        // Again: nothing changes, nothing is audited.
        using var again = await api.SendAsync(HttpMethod.Post, $"/devices/{device.Id}/revoke");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        await using var last = api.Db();
        Assert.Equal(row.RevokedAt, (await last.Devices.SingleAsync(d => d.Id == device.Id, Ct)).RevokedAt);
        Assert.Equal(1, await last.AuditLog.CountAsync(a => a.TargetId == device.Id, Ct));
    }

    /// <summary>Concurrent revokes all succeed; the device is revoked and audited once.</summary>
    [Fact]
    public async Task Concurrent_revokes_are_one_revocation()
    {
        await using var api = await Api.StartAsync(postgres);
        var (device, _) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            api.SendAsync(HttpMethod.Post, $"/devices/{device.Id}/revoke")));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        foreach (var response in responses)
        {
            response.Dispose();
        }

        await using var db = api.Db();
        Assert.Equal(1, await db.AuditLog.CountAsync(a => a.TargetId == device.Id && a.Action == "device.revoked", Ct));
    }

    /// <summary>A revoke racing an edit always succeeds; the edit succeeds or gets 412, never a 500.</summary>
    [Fact]
    public async Task A_revoke_racing_an_edit_succeeds()
    {
        await using var api = await Api.StartAsync(postgres);
        for (var round = 0; round < 5; round++)
        {
            var (device, _) = await postgres.PairedDeviceAsync(api.Tenant.Organization.Id);

            var revoke = api.SendAsync(HttpMethod.Post, $"/devices/{device.Id}/revoke");
            var edit = api.SendAsync(HttpMethod.Patch, $"/devices/{device.Id}", new { name = $"Renamed {round}" });
            using var revoked = await revoke;
            using var edited = await edit;

            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
            Assert.Contains(edited.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.PreconditionFailed });
            await using var db = api.Db();
            Assert.NotNull((await db.Devices.SingleAsync(d => d.Id == device.Id, Ct)).RevokedAt);
        }
    }

    [Fact]
    public async Task Revoking_an_unknown_device_is_404()
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Post, $"/devices/{Guid.CreateVersion7()}/revoke");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static DeviceAccessToken Token(Guid deviceId, Guid credentialId) => new()
    {
        TokenHash = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
        DeviceId = deviceId,
        CredentialId = credentialId,
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(15),
    };

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    /// <summary>The API on the test database, with a fresh organization whose member sends every request.</summary>
    private sealed class Api(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        private readonly HttpClient _client = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<Api> StartAsync(PostgresFixture postgres, Role role = Role.Administrator)
        {
            var tenant = await postgres.TenantAsync(role);
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
            return new Api(app, postgres, tenant);
        }

        public Signora.Core.Data.SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            object? body = null,
            Action<HttpRequestMessage>? configure = null,
            SeededTenant? sender = null)
        {
            sender ??= tenant;
            var request = new HttpRequestMessage(method, TestApi.AppHost + "/api/v1" + path)
            {
                Content = body switch
                {
                    null => null,
                    HttpContent content => content,
                    _ => JsonContent.Create(body),
                },
            };
            TestAuth.SignIn(request.Headers, sender.User.Id, sender.Organization.Id);
            request.Headers.Add(TestAuth.RoleHeader, sender.Membership.Role.ToString().ToLowerInvariant());
            if (method != HttpMethod.Get)
            {
                TestAuth.AddAntiforgery(request, app, sender.User.Id);
            }

            configure?.Invoke(request);
            return _client.SendAsync(request, Ct);
        }

        public async Task<Guid> CreateAsync(object body)
        {
            using var response = await SendAsync(HttpMethod.Post, "/devices", body);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadAsync(response)).GetProperty("id").GetGuid();
        }

        public async Task<List<Guid>> ListIdsAsync(string query)
        {
            using var response = await SendAsync(HttpMethod.Get, "/devices" + query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return [.. (await ReadAsync(response)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await app.DisposeAsync();
        }
    }
}
