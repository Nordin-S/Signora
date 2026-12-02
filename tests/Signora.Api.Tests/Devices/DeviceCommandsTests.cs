using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// Device commands (D17; api-spec.md §4.2, §8.2, sync-protocol.md §10), against PostgreSQL. Threats DEV-1 (a command
/// reaches its own device only, once; another device's results are ignored), DEV-3 and DEV-7 (bounded results),
/// WEB-2 (antiforgery on issue) and WEB-5 (cross-tenant cases are in <c>CrossTenantEndpoints</c>) of security.md.
/// </summary>
public sealed class DeviceCommandsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_administrator_issues_both_commands_with_an_audit_entry_and_the_list_shows_them()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, _) = await world.PairedDeviceAsync();

        using var reboot = await world.IssueAsync(device.Id, new { type = "reboot" });
        using var logs = await world.IssueAsync(device.Id, new { type = "upload_logs" });
        using var logsSince = await world.IssueAsync(device.Id, new { type = "upload_logs", payload = new { sinceHours = 168 } });

        Assert.Equal(HttpStatusCode.Created, reboot.StatusCode);
        var body = await reboot.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("reboot", body.GetProperty("type").GetString());
        Assert.Equal("pending", body.GetProperty("status").GetString());
        Assert.Equal("{}", body.GetProperty("payload").GetRawText());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("result").ValueKind);
        Assert.Equal(world.Tenant.User.Id, body.GetProperty("createdBy").GetGuid());
        Assert.InRange(body.GetProperty("expiresAt").GetDateTimeOffset() - body.GetProperty("createdAt").GetDateTimeOffset(), TimeSpan.FromHours(23.9), TimeSpan.FromHours(24.1));
        Assert.Equal(24, (await logs.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("payload").GetProperty("sinceHours").GetInt32());
        Assert.Equal(168, (await logsSince.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("payload").GetProperty("sinceHours").GetInt32());

        await using var db = world.Db();
        var audit = await db.AuditLog.Where(a => a.Action == "device.command_issued").OrderBy(a => a.Id).ToListAsync(Ct);
        Assert.Equal(3, audit.Count);
        Assert.All(audit, a =>
        {
            Assert.Equal(world.Tenant.User.Id, a.ActorUserId);
            Assert.Equal("device", a.TargetType);
            Assert.Equal(device.Id, a.TargetId);
        });
        Assert.Equal("reboot", Json(audit[0].Details).GetProperty("type").GetString());
        Assert.Equal(168, Json(audit[2].Details).GetProperty("sinceHours").GetInt32());

        using var list = await world.AsAsync("viewer", HttpMethod.Get, $"/api/v1/devices/{device.Id}/commands");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var items = (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray().ToList();
        // Newest first.
        Assert.Equal(["upload_logs", "upload_logs", "reboot"], items.Select(i => i.GetProperty("type").GetString()));
        Assert.Equal(168, items[0].GetProperty("payload").GetProperty("sinceHours").GetInt32());
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("editor")]
    public async Task Only_an_administrator_can_issue_a_command(string role)
    {
        await using var world = await World.StartAsync(postgres);
        var (device, _) = await world.PairedDeviceAsync();

        using var response = await world.AsAsync(role, HttpMethod.Post, $"/api/v1/devices/{device.Id}/commands", new { type = "reboot" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = world.Db();
        Assert.False(await db.DeviceCommands.AnyAsync(Ct));
    }

    [Fact]
    public async Task Issuing_needs_the_antiforgery_header()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, _) = await world.PairedDeviceAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, TestApi.AppHost + $"/api/v1/devices/{device.Id}/commands")
        {
            Content = JsonContent.Create(new { type = "reboot" }),
        };
        TestAuth.SignIn(request.Headers, world.Tenant.User.Id, world.Tenant.Organization.Id);

        using var response = await world.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var db = world.Db();
        Assert.False(await db.DeviceCommands.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_command_needs_a_known_type_and_a_valid_payload()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, _) = await world.PairedDeviceAsync();

        async Task<string[]> ErrorsAsync(object body)
        {
            using var response = await world.IssueAsync(device.Id, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("errors", out var e) ? e : default;
            return errors.ValueKind == JsonValueKind.Object ? [.. errors.EnumerateObject().Select(p => p.Name)] : [];
        }

        Assert.Equal(["type"], await ErrorsAsync(new { payload = new { sinceHours = 1 } }));
        Assert.Equal(["payload.sinceHours"], await ErrorsAsync(new { type = "upload_logs", payload = new { sinceHours = 0 } }));
        Assert.Equal(["payload.sinceHours"], await ErrorsAsync(new { type = "upload_logs", payload = new { sinceHours = 169 } }));
        Assert.Equal(["payload.sinceHours"], await ErrorsAsync(new { type = "reboot", payload = new { sinceHours = 1 } }));
        // An unknown name, an integer for the enum and a fractional number are refused by binding.
        Assert.Empty(await ErrorsAsync(new { type = "format_disk" }));
        Assert.Empty(await ErrorsAsync(new { type = 1 }));
        Assert.Empty(await ErrorsAsync(new { type = "upload_logs", payload = new { sinceHours = 1.5 } }));
        await using var db = world.Db();
        Assert.False(await db.DeviceCommands.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_revoked_device_and_an_unclaimed_one_take_no_commands_and_another_tenants_device_is_unknown()
    {
        await using var world = await World.StartAsync(postgres);
        var (revoked, _) = await world.PairedDeviceAsync();
        using (var revoke = await world.AsAsync("administrator", HttpMethod.Post, $"/api/v1/devices/{revoked.Id}/revoke"))
        {
            Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        }

        var pending = new Device { Name = "Not claimed" };
        await using (var db = world.Db())
        {
            db.Devices.Add(pending);
            await db.SaveChangesAsync(Ct);
        }

        var other = await postgres.TenantAsync(Role.Administrator);
        var foreign = new Device { Name = "Theirs", ActivatedAt = DateTimeOffset.UtcNow };
        await using (var db = postgres.CreateContext(other.Organization.Id))
        {
            db.Devices.Add(foreign);
            await db.SaveChangesAsync(Ct);
        }

        using var onRevoked = await world.IssueAsync(revoked.Id, new { type = "reboot" });
        using var onPending = await world.IssueAsync(pending.Id, new { type = "reboot" });
        using var onForeign = await world.IssueAsync(foreign.Id, new { type = "reboot" });

        Assert.Equal(HttpStatusCode.Conflict, onRevoked.StatusCode);
        Assert.Equal("device_revoked", (await onRevoked.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Conflict, onPending.StatusCode);
        Assert.Equal("device_not_activated", (await onPending.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, onForeign.StatusCode);
        await using var check = postgres.CreateContext(other.Organization.Id);
        Assert.False(await check.DeviceCommands.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_device_holds_at_most_five_open_commands()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, _) = await world.PairedDeviceAsync();
        // Sequential, so the count is exact; the last one is refused.
        for (var i = 0; i < DeviceCommand.MaxOpenPerDevice; i++)
        {
            using var ok = await world.IssueAsync(device.Id, new { type = "reboot" });
            Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        }

        using var refused = await world.IssueAsync(device.Id, new { type = "reboot" });

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("too_many_commands", (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Concurrent_issues_never_go_over_the_open_limit()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, _) = await world.PairedDeviceAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => world.IssueAsync(device.Id, new { type = "reboot" })));

        Assert.Equal(DeviceCommand.MaxOpenPerDevice, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(12 - DeviceCommand.MaxOpenPerDevice, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        await using var db = world.Db();
        Assert.Equal(DeviceCommand.MaxOpenPerDevice, await db.DeviceCommands.CountAsync(Ct));
    }

    [Fact]
    public async Task A_check_in_delivers_a_command_to_its_own_device_once_and_marks_it_delivered()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var (_, otherToken) = await world.PairedDeviceAsync();
        var first = await world.IssueIdAsync(device.Id, new { type = "upload_logs", payload = new { sinceHours = 6 } });
        var second = await world.IssueIdAsync(device.Id, new { type = "reboot" });

        var other = await world.CheckInAsync(otherToken);
        var delivered = await world.CheckInAsync(token);
        var again = await world.CheckInAsync(token);

        Assert.Empty(other);
        Assert.Equal([first, second], delivered.Select(c => c.GetProperty("id").GetGuid()));
        Assert.Equal("upload_logs", delivered[0].GetProperty("type").GetString());
        Assert.Equal(6, delivered[0].GetProperty("payload").GetProperty("sinceHours").GetInt32());
        Assert.Equal("{}", delivered[1].GetProperty("payload").GetRawText());
        Assert.Empty(again);
        await using var db = world.Db();
        var rows = await db.DeviceCommands.ToListAsync(Ct);
        Assert.All(rows, r =>
        {
            Assert.Equal(DeviceCommandStatus.Delivered, r.Status);
            Assert.NotNull(r.DeliveredAt);
        });
    }

    [Fact]
    public async Task Concurrent_check_ins_of_one_device_deliver_a_command_exactly_once()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var ids = new[]
        {
            await world.IssueIdAsync(device.Id, new { type = "reboot" }),
            await world.IssueIdAsync(device.Id, new { type = "upload_logs" }),
            await world.IssueIdAsync(device.Id, new { type = "upload_logs" }),
        };

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => world.CheckInAsync(token)));

        var seen = answers.SelectMany(a => a.Select(c => c.GetProperty("id").GetGuid())).ToList();
        Assert.Equal(ids.Order(), seen.Order());
    }

    [Fact]
    public async Task A_command_past_its_expiry_is_not_delivered_and_is_listed_as_expired()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var id = await world.IssueIdAsync(device.Id, new { type = "reboot" });
        await world.SetExpiryAsync(id, DateTimeOffset.UtcNow.AddMinutes(-1));

        var delivered = await world.CheckInAsync(token);

        Assert.Empty(delivered);
        using var list = await world.AsAsync("viewer", HttpMethod.Get, $"/api/v1/devices/{device.Id}/commands");
        var item = (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items")[0];
        Assert.Equal("expired", item.GetProperty("status").GetString());
        // Not yet swept: the row still says pending until ExpireCommands runs.
        await using var db = world.Db();
        Assert.Equal(DeviceCommandStatus.Pending, (await db.DeviceCommands.SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task A_reboot_result_completes_the_command_and_a_failure_keeps_its_error()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var reboot = await world.IssueIdAsync(device.Id, new { type = "reboot" });
        var logs = await world.IssueIdAsync(device.Id, new { type = "upload_logs" });
        await world.CheckInAsync(token);

        using var response = await world.CheckInRawAsync(token, new
        {
            commandResults = new object[]
            {
                new { commandId = reboot, status = "succeeded", result = new { }, unknown = "dropped" },
                new { commandId = logs, status = "failed", result = new { error = "journalctl_failed", extra = "dropped" } },
            },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = world.Db();
        var rebootRow = await db.DeviceCommands.SingleAsync(c => c.Id == reboot, Ct);
        var logsRow = await db.DeviceCommands.SingleAsync(c => c.Id == logs, Ct);
        Assert.Equal(DeviceCommandStatus.Succeeded, rebootRow.Status);
        Assert.Empty(Json(rebootRow.Result!).EnumerateObject());
        Assert.NotNull(rebootRow.CompletedAt);
        Assert.Equal(DeviceCommandStatus.Failed, logsRow.Status);
        // Only the members the server reads are kept.
        Assert.Equal(["error"], Json(logsRow.Result!).EnumerateObject().Select(p => p.Name));
        Assert.Equal("journalctl_failed", Json(logsRow.Result!).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_result_is_applied_only_to_a_command_delivered_to_the_calling_device()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var (_, otherToken) = await world.PairedDeviceAsync();
        var delivered = await world.IssueIdAsync(device.Id, new { type = "reboot" });
        await world.CheckInAsync(token);
        var pending = await world.IssueIdAsync(device.Id, new { type = "reboot" });
        var foreign = await ForeignCommandAsync(world);

        // The other device answers for the first device's command; the first answers for one that is still pending
        // and for another organization's.
        using (var stolen = await world.CheckInRawAsync(otherToken, Results(delivered, "succeeded")))
        {
            Assert.Equal(HttpStatusCode.OK, stolen.StatusCode);
        }

        using (var early = await world.CheckInRawAsync(token, Results(pending, "succeeded"), Results(foreign, "succeeded"), Results(Guid.CreateVersion7(), "succeeded")))
        {
            Assert.Equal(HttpStatusCode.OK, early.StatusCode);
        }

        await using var db = world.Db();
        Assert.Equal(DeviceCommandStatus.Delivered, (await db.DeviceCommands.SingleAsync(c => c.Id == delivered, Ct)).Status);
        // The early answer arrived in the check-in that also delivered the pending command: not a result.
        Assert.Equal(DeviceCommandStatus.Delivered, (await db.DeviceCommands.SingleAsync(c => c.Id == pending, Ct)).Status);
        await using var theirs = postgres.CreateContext(foreign.Organization);
        Assert.Equal(DeviceCommandStatus.Pending, (await theirs.DeviceCommands.SingleAsync(c => c.Id == foreign.Id, Ct)).Status);

        // The owner answers once; a repeat, and a different answer to the same command, change nothing.
        using (var ok = await world.CheckInRawAsync(token, Results(delivered, "succeeded")))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using (var repeat = await world.CheckInRawAsync(token, Results(delivered, "failed", error: "late")))
        {
            Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        }

        var done = await db.DeviceCommands.AsNoTracking().SingleAsync(c => c.Id == delivered, Ct);
        Assert.Equal(DeviceCommandStatus.Succeeded, done.Status);
        Assert.Empty(Json(done.Result!).EnumerateObject());
    }

    [Fact]
    public async Task A_result_for_an_expired_command_is_ignored()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var expired = await world.IssueIdAsync(device.Id, new { type = "reboot" });
        await world.CheckInAsync(token);
        await using (var db = world.Db())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE device_command SET status = 'expired' WHERE id = {expired}", Ct);
        }

        using (var response = await world.CheckInRawAsync(token, Results(expired, "succeeded")))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await using var check = world.Db();
        Assert.Equal(DeviceCommandStatus.Expired, (await check.DeviceCommands.SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task A_result_for_a_delivered_command_past_its_expiry_is_ignored()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var late = await world.IssueIdAsync(device.Id, new { type = "reboot" });
        await world.CheckInAsync(token);
        await world.SetExpiryAsync(late, DateTimeOffset.UtcNow.AddMinutes(-1));

        using (var response = await world.CheckInRawAsync(token, Results(late, "succeeded")))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await using var db = world.Db();
        Assert.Equal(DeviceCommandStatus.Delivered, (await db.DeviceCommands.SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task Check_ins_racing_a_revoke_never_deadlock()
    {
        // One lock order (device, then its commands): a deadlock would surface as a 500 (40P01) from either side.
        for (var round = 0; round < 6; round++)
        {
            await using var world = await World.StartAsync(postgres);
            var (device, token) = await world.PairedDeviceAsync();
            var id = await world.IssueIdAsync(device.Id, new { type = "reboot" });
            await world.IssueIdAsync(device.Id, new { type = "upload_logs" });
            await world.CheckInAsync(token);
            await world.IssueIdAsync(device.Id, new { type = "reboot" });

            var checkIns = Enumerable.Range(0, 4).Select(_ => world.CheckInRawAsync(token, Results(id, "succeeded")));
            var revoke = world.AsAsync("administrator", HttpMethod.Post, $"/api/v1/devices/{device.Id}/revoke");
            var responses = await Task.WhenAll(checkIns.Append(revoke));

            Assert.All(responses.Take(4), r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Unauthorized }));
            Assert.Equal(HttpStatusCode.OK, responses[4].StatusCode);
            await using var db = world.Db();
            Assert.All(await db.DeviceCommands.ToListAsync(Ct), c => Assert.NotEqual(DeviceCommandStatus.Pending, c.Status));
            foreach (var r in responses)
            {
                r.Dispose();
            }
        }
    }

    [Fact]
    public async Task A_succeeded_upload_logs_carries_the_servers_logId_and_without_an_upload_it_failed()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var uploaded = await world.IssueIdAsync(device.Id, new { type = "upload_logs" });
        var claimed = await world.IssueIdAsync(device.Id, new { type = "upload_logs" });
        await world.CheckInAsync(token);
        var upload = new DeviceLogUpload { DeviceId = device.Id, CommandId = uploaded, StorageKey = "logs/x/y/z.jsonl.gz", SizeBytes = 10 };
        await using (var db = world.Db())
        {
            db.DeviceLogUploads.Add(upload);
            await db.SaveChangesAsync(Ct);
        }

        // The device names a logId of its own for the first, and claims success for the second without uploading.
        using var response = await world.CheckInRawAsync(token, new
        {
            commandResults = new object[]
            {
                new { commandId = uploaded, status = "succeeded", result = new { logId = Guid.CreateVersion7() } },
                new { commandId = claimed, status = "succeeded", result = new { logId = Guid.CreateVersion7() } },
            },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = world.Db();
        var first = await check.DeviceCommands.SingleAsync(c => c.Id == uploaded, Ct);
        var second = await check.DeviceCommands.SingleAsync(c => c.Id == claimed, Ct);
        Assert.Equal(DeviceCommandStatus.Succeeded, first.Status);
        Assert.Equal(upload.Id, Json(first.Result!).GetProperty("logId").GetGuid());
        Assert.Equal(DeviceCommandStatus.Failed, second.Status);
        Assert.Equal("upload_missing", Json(second.Result!).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Results_are_bounded_and_a_broken_limit_is_a_400_that_stores_nothing()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var id = await world.IssueIdAsync(device.Id, new { type = "reboot" });
        await world.CheckInAsync(token);

        var tooMany = new { commandResults = Enumerable.Range(0, 21).Select(_ => new { commandId = id, status = "succeeded" }) };
        var errors = new[]
        {
            new { commandResults = new object[] { new { commandId = id, status = "failed", result = new { error = new string('x', 201) } } } },
            new { commandResults = new object[] { new { commandId = id, status = "failed", result = new { error = "bell\u0007" } } } },
            new { commandResults = new object[] { new { status = "succeeded" } } },
            new { commandResults = new object[] { new { commandId = id } } },
        };

        foreach (var body in errors)
        {
            using var response = await world.CheckInRawAsync(token, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        using var many = await world.CheckInRawAsync(token, tooMany);
        Assert.Equal(HttpStatusCode.BadRequest, many.StatusCode);
        using var notObjects = await world.CheckInRawAsync(token, new { commandResults = new object?[] { null } });
        Assert.Equal(HttpStatusCode.BadRequest, notObjects.StatusCode);
        await using var db = world.Db();
        Assert.Equal(DeviceCommandStatus.Delivered, (await db.DeviceCommands.SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task Revoking_a_device_expires_its_open_commands()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        await world.IssueIdAsync(device.Id, new { type = "reboot" });
        await world.IssueIdAsync(device.Id, new { type = "upload_logs" });
        await world.CheckInAsync(token);
        await world.IssueIdAsync(device.Id, new { type = "reboot" });

        using var revoke = await world.AsAsync("administrator", HttpMethod.Post, $"/api/v1/devices/{device.Id}/revoke");

        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        await using var db = world.Db();
        Assert.All(await db.DeviceCommands.ToListAsync(Ct), c => Assert.Equal(DeviceCommandStatus.Expired, c.Status));
        var audit = await db.AuditLog.SingleAsync(a => a.Action == "device.revoked", Ct);
        Assert.Equal(3, Json(audit.Details).GetProperty("expiredCommands").GetInt32());
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private static object Results(Guid id, string status, string? error = null) =>
        new { commandResults = new object[] { new { commandId = id, status, result = error is null ? new { } : (object)new { error } } } };

    /// <summary>A second organization's pending command, which this device must never be able to answer.</summary>
    private async Task<ForeignCommand> ForeignCommandAsync(World world)
    {
        var other = await postgres.TenantAsync(Role.Administrator);
        var device = new Device { Name = "Theirs", ActivatedAt = DateTimeOffset.UtcNow };
        await using var db = postgres.CreateContext(other.Organization.Id);
        db.Devices.Add(device);
        var command = new DeviceCommand
        {
            DeviceId = device.Id,
            Type = DeviceCommandType.Reboot,
            Payload = "{}",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };
        db.DeviceCommands.Add(command);
        await db.SaveChangesAsync(Ct);
        return new ForeignCommand(command.Id, other.Organization.Id);
    }

    private readonly record struct ForeignCommand(Guid Id, Guid Organization)
    {
        public static implicit operator Guid(ForeignCommand c) => c.Id;
    }

    private sealed class World(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        public HttpClient Client { get; } = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<World> StartAsync(PostgresFixture postgres)
        {
            var tenant = await postgres.TenantAsync(Role.Administrator);
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
            return new World(app, postgres, tenant);
        }

        public SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        public async Task<(Device Device, string Token)> PairedDeviceAsync()
        {
            var player = new TestDevice();
            var (device, _) = await player.ClaimAsync(postgres, tenant.Organization.Id);
            using var issued = await player.TokenAsync(Client);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;
            return (device, token);
        }

        public Task<HttpResponseMessage> IssueAsync(Guid deviceId, object body) =>
            AsAsync("administrator", HttpMethod.Post, $"/api/v1/devices/{deviceId}/commands", body);

        public async Task<Guid> IssueIdAsync(Guid deviceId, object body)
        {
            using var response = await IssueAsync(deviceId, body);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }

        public Task<HttpResponseMessage> AsAsync(string role, HttpMethod method, string path, object? body = null)
        {
            var request = new HttpRequestMessage(method, TestApi.AppHost + path) { Content = body is null ? null : JsonContent.Create(body) };
            TestAuth.SignIn(request.Headers, tenant.User.Id, tenant.Organization.Id);
            request.Headers.Add(TestAuth.RoleHeader, role);
            if (method != HttpMethod.Get)
            {
                TestAuth.AddAntiforgery(request, app, tenant.User.Id);
            }

            return Client.SendAsync(request, Ct);
        }

        /// <summary>A check-in with this body (merged: several result objects add their entries); returns the response.</summary>
        public Task<HttpResponseMessage> CheckInRawAsync(string token, params object[] bodies)
        {
            var merged = new Dictionary<string, object?> { ["status"] = "idle" };
            var results = new List<JsonElement>();
            foreach (var body in bodies)
            {
                var json = JsonSerializer.SerializeToElement(body);
                foreach (var property in json.EnumerateObject())
                {
                    if (property.Name == "commandResults" && property.Value.ValueKind == JsonValueKind.Array)
                    {
                        results.AddRange(property.Value.EnumerateArray());
                    }
                    else
                    {
                        merged[property.Name] = property.Value;
                    }
                }
            }

            if (results.Count > 0)
            {
                merged["commandResults"] = results;
            }

            var request = new HttpRequestMessage(HttpMethod.Post, TestApi.DeviceHost + "/device/v1/check-in") { Content = JsonContent.Create(merged) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request, Ct);
        }

        /// <summary>The commands a check-in returns.</summary>
        public async Task<List<JsonElement>> CheckInAsync(string token)
        {
            using var response = await CheckInRawAsync(token, new { });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("commands").EnumerateArray().Select(c => c.Clone())];
        }

        public async Task SetExpiryAsync(Guid commandId, DateTimeOffset expiresAt)
        {
            await using var db = postgres.CreateContext(tenant.Organization.Id);
            // expires_at has no setter: the test moves the clock of one row.
            await db.Database.ExecuteSqlAsync($"UPDATE device_command SET expires_at = {expiresAt} WHERE id = {commandId}", Ct);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }
}
