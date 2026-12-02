using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// <c>POST /device/v1/logs</c> and the log bundle endpoints (api-spec.md §4.2, §8.7), against PostgreSQL and Garage.
/// Threats DEV-4 (G7: only an <c>upload_logs</c> command delivered to the calling device takes one upload; a retry,
/// concurrent or not, gets the first <c>logId</c>), DEV-1 (another device's or tenant's command is a <c>404</c>)
/// and DEV-7 (10 MiB, counted while the body streams in) of security.md.
/// </summary>
public sealed class DeviceLogsTests(PostgresFixture postgres, GarageFixture garage) : IClassFixture<GarageFixture>
{
    private const long TenMiB = 10L * 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A small gzip stream header followed by filler: the server checks the magic number, not the content.</summary>
    private static byte[] Gzip(int size = 64)
    {
        var bytes = new byte[size];
        bytes[0] = 0x1f;
        bytes[1] = 0x8b;
        return bytes;
    }

    [Fact]
    public async Task A_delivered_upload_logs_command_takes_one_upload_and_a_retry_gets_the_same_logId()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);
        var body = Gzip(1234);

        using var first = await world.UploadAsync(token, command, body);
        using var retry = await world.UploadAsync(token, command, body);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var logId = (await first.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid();
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(logId, (await retry.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid());
        await using var db = world.Db();
        var row = await db.DeviceLogUploads.SingleAsync(Ct);
        Assert.Equal((logId, device.Id, command, 1234L), (row.Id, row.DeviceId, row.CommandId, row.SizeBytes));
        Assert.Equal($"logs/{world.Tenant.Organization.Id}/{device.Id}/{logId}.jsonl.gz", row.StorageKey);
        Assert.Equal(1234L, await garage.Storage.GetSizeAsync(row.StorageKey, Ct));
        // The upload does not answer the command: that is the next check-in's result.
        Assert.Equal(DeviceCommandStatus.Delivered, (await db.DeviceCommands.SingleAsync(Ct)).Status);

        // After the device reported success, a late retry of the upload still gets its logId.
        using (var reported = await world.CheckInAsync(token, new { commandResults = new[] { new { commandId = command, status = "succeeded", result = new { logId } } } }))
        {
            Assert.Equal(HttpStatusCode.OK, reported.StatusCode);
        }

        using var late = await world.UploadAsync(token, command, body);
        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        Assert.Equal(logId, (await late.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid());
        var result = (await db.DeviceCommands.AsNoTracking().SingleAsync(Ct)).Result!;
        Assert.Equal(logId, JsonDocument.Parse(result).RootElement.GetProperty("logId").GetGuid());
    }

    [Fact]
    public async Task Concurrent_uploads_for_one_command_end_with_one_stored_log_and_the_same_logId()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => world.UploadAsync(token, command, Gzip(5000))));

        // One runs; the others get 409 while it does and 200 once it is done.
        var statuses = responses.Select(r => r.StatusCode).ToList();
        Assert.Equal(1, statuses.Count(s => s == HttpStatusCode.Created));
        Assert.All(statuses, s => Assert.Contains(s, new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.Conflict }));
        var ids = new List<Guid>();
        foreach (var response in responses)
        {
            if (response.StatusCode != HttpStatusCode.Conflict)
            {
                ids.Add((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid());
            }

            response.Dispose();
        }

        Assert.Single(ids.Distinct());
        await using var db = world.Db();
        var row = await db.DeviceLogUploads.SingleAsync(Ct);
        Assert.Equal(ids[0], row.Id);
        Assert.Equal(5000L, await garage.Storage.GetSizeAsync(row.StorageKey, Ct));
        using var retry = await world.UploadAsync(token, command, Gzip(5000));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(row.Id, (await retry.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid());
    }

    [Fact]
    public async Task Only_a_command_delivered_to_the_calling_device_takes_an_upload()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var (other, otherToken) = await world.PairedDeviceAsync();
        var delivered = await world.DeliveredCommandAsync(device, token);
        var pending = await world.IssueAsync(device.Id, new { type = "upload_logs" });
        var reboot = await world.IssueAsync(other.Id, new { type = "reboot" });
        var expired = await world.IssueAsync(other.Id, new { type = "upload_logs" });
        using (var delivery = await world.CheckInAsync(otherToken, new { }))
        {
            Assert.Equal(HttpStatusCode.OK, delivery.StatusCode);
        }

        var foreign = await ForeignCommandAsync();

        // Not delivered yet, not an upload, delivered but expired, someone else's, another tenant's, unknown.
        await world.SetExpiryAsync(expired, DateTimeOffset.UtcNow.AddMinutes(-1));
        var cases = new (string Name, string Token, Guid Command)[]
        {
            ("pending", token, pending),
            ("reboot", otherToken, reboot),
            ("expired", otherToken, expired),
            ("another device's", otherToken, delivered),
            ("another tenant's", token, foreign),
            ("unknown", token, Guid.CreateVersion7()),
        };

        foreach (var (name, caseToken, command) in cases)
        {
            using var response = await world.UploadAsync(caseToken, command, Gzip());
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{name}: {response.StatusCode}");
        }

        await using var db = world.Db();
        Assert.False(await db.DeviceLogUploads.AnyAsync(Ct));
        // Without a token there is nothing at all.
        using var anonymous = await world.UploadAsync(null, delivered, Gzip());
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task A_request_without_a_commandId_or_with_a_body_that_is_not_gzip_stores_nothing()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);

        using var noCommand = await world.SendAsync(token, "/device/v1/logs", new ByteArrayContent(Gzip()) { Headers = { ContentType = new("application/gzip") } });
        using var notGzip = await world.UploadAsync(token, command, "plain text, not gzip"u8.ToArray());
        using var empty = await world.UploadAsync(token, command, []);
        using var wrongType = await world.UploadAsync(token, command, Gzip(), contentType: "application/json");
        using var noType = await world.UploadAsync(token, command, Gzip(), contentType: null);

        Assert.Equal(HttpStatusCode.BadRequest, noCommand.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, notGzip.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, wrongType.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, noType.StatusCode);
        Assert.Equal("unsupported_media_type", (await wrongType.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        Assert.Equal("unsupported_media_type", (await noType.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        await using var db = world.Db();
        Assert.False(await db.DeviceLogUploads.AnyAsync(Ct));
        // The command is still open: the device may try again with a good bundle.
        using var good = await world.UploadAsync(token, command, Gzip());
        Assert.Equal(HttpStatusCode.Created, good.StatusCode);
    }

    [Fact]
    public async Task A_bundle_of_exactly_10_MiB_is_stored_and_one_byte_more_is_refused_even_without_a_content_length()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);

        // Chunked: no Content-Length, so only the count while streaming can stop it.
        using var over = await world.UploadStreamAsync(token, command, TenMiB + 1);
        await using (var none = world.Db())
        {
            Assert.False(await none.DeviceLogUploads.AnyAsync(Ct));
        }

        using var declared = await world.UploadAsync(token, command, Gzip((int)TenMiB + 1));
        using var exact = await world.UploadStreamAsync(token, command, TenMiB);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.StatusCode);
        Assert.Equal(HttpStatusCode.Created, exact.StatusCode);
        await using var db = world.Db();
        var row = await db.DeviceLogUploads.SingleAsync(Ct);
        Assert.Equal(TenMiB, row.SizeBytes);
        Assert.Equal(TenMiB, await garage.Storage.GetSizeAsync(row.StorageKey, Ct));
    }

    [Fact]
    public async Task An_administrator_lists_and_downloads_bundles_through_a_short_presigned_redirect_and_the_download_is_audited()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);
        using var upload = await world.UploadAsync(token, command, Gzip(300));
        var logId = (await upload.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid();

        using var list = await world.AsAsync("administrator", HttpMethod.Get, $"/api/v1/devices/{device.Id}/log-uploads");
        var items = (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray().ToList();
        using var download = await world.AsAsync("administrator", HttpMethod.Get, $"/api/v1/devices/{device.Id}/log-uploads/{logId}/download");

        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var item = Assert.Single(items);
        Assert.Equal((logId, command, 300L), (item.GetProperty("id").GetGuid(), item.GetProperty("commandId").GetGuid(), item.GetProperty("sizeBytes").GetInt64()));
        Assert.DoesNotContain("storageKey", item.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Redirect, download.StatusCode);
        Assert.Equal("no-store", download.Headers.CacheControl?.ToString());
        var location = download.Headers.Location!;
        Assert.Contains($"/logs/{world.Tenant.Organization.Id}/{device.Id}/{logId}.jsonl.gz", location.AbsolutePath, StringComparison.Ordinal);
        Assert.InRange(int.Parse(HttpUtility.ParseQueryString(location.Query)["X-Amz-Expires"]!), 295, 300);
        await using var db = world.Db();
        var audit = await db.AuditLog.SingleAsync(a => a.Action == "device.log_downloaded", Ct);
        Assert.Equal((world.Tenant.User.Id, "device", device.Id), (audit.ActorUserId, audit.TargetType, audit.TargetId));
        Assert.Equal(logId, JsonDocument.Parse(audit.Details).RootElement.GetProperty("logId").GetGuid());
        Assert.DoesNotContain("X-Amz", audit.Details, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("editor")]
    public async Task Below_administrator_nobody_lists_or_downloads_bundles(string role)
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);
        using var upload = await world.UploadAsync(token, command, Gzip());
        var logId = (await upload.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid();

        using var list = await world.AsAsync(role, HttpMethod.Get, $"/api/v1/devices/{device.Id}/log-uploads");
        using var download = await world.AsAsync(role, HttpMethod.Get, $"/api/v1/devices/{device.Id}/log-uploads/{logId}/download");

        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
    }

    [Fact]
    public async Task A_bundle_is_downloaded_through_its_own_device_only()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var (other, _) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);
        using var upload = await world.UploadAsync(token, command, Gzip());
        var logId = (await upload.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid();

        using var wrongDevice = await world.AsAsync("administrator", HttpMethod.Get, $"/api/v1/devices/{other.Id}/log-uploads/{logId}/download");
        using var unknown = await world.AsAsync("administrator", HttpMethod.Get, $"/api/v1/devices/{device.Id}/log-uploads/{Guid.CreateVersion7()}/download");

        Assert.Equal(HttpStatusCode.NotFound, wrongDevice.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        await using var db = world.Db();
        Assert.False(await db.AuditLog.AnyAsync(a => a.Action == "device.log_downloaded", Ct));
    }

    [Fact]
    public async Task While_another_upload_holds_the_commands_lock_a_second_gets_409_without_its_body_being_read()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);

        // Another session holds the lock, as a running upload would.
        await using var holder = new Npgsql.NpgsqlConnection(postgres.AppConnectionString);
        await holder.OpenAsync(Ct);
        await using (var lockCommand = new Npgsql.NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended($1, 0))", holder) { Parameters = { new() { Value = command.ToString() } } })
        {
            await lockCommand.ExecuteNonQueryAsync(Ct);
        }

        var body = new GeneratedStream(TenMiB);
        var content = new StreamContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
        using var busy = await world.SendAsync(token, $"/device/v1/logs?commandId={command}", content);

        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Equal("upload_in_progress", (await busy.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        // The body was not consumed (the transport may have read a first chunk ahead).
        Assert.True(body.Position < TenMiB / 2, $"read {body.Position} bytes");
        await using (var unlock = new Npgsql.NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended($1, 0))", holder) { Parameters = { new() { Value = command.ToString() } } })
        {
            await unlock.ExecuteNonQueryAsync(Ct);
        }

        using var free = await world.UploadAsync(token, command, Gzip());
        Assert.Equal(HttpStatusCode.Created, free.StatusCode);
    }

    [Fact]
    public async Task Bundles_older_than_30_days_are_not_listed_or_downloaded()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var command = await world.DeliveredCommandAsync(device, token);
        using var upload = await world.UploadAsync(token, command, Gzip());
        var logId = (await upload.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("logId").GetGuid();
        await using (var db = world.Db())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE device_log_upload SET created_at = now() - interval '31 days' WHERE id = {logId}", Ct);
        }

        using var list = await world.AsAsync("administrator", HttpMethod.Get, $"/api/v1/devices/{device.Id}/log-uploads");
        using var download = await world.AsAsync("administrator", HttpMethod.Get, $"/api/v1/devices/{device.Id}/log-uploads/{logId}/download");

        Assert.Empty((await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
    }

    /// <summary>A delivered <c>upload_logs</c> command of another organization's device.</summary>
    private async Task<Guid> ForeignCommandAsync()
    {
        var other = await postgres.TenantAsync(Role.Administrator);
        var device = new Device { Name = "Theirs", ActivatedAt = DateTimeOffset.UtcNow };
        var command = new DeviceCommand
        {
            DeviceId = device.Id,
            Type = DeviceCommandType.UploadLogs,
            Payload = "{\"sinceHours\":24}",
            Status = DeviceCommandStatus.Delivered,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };
        await using var db = postgres.CreateContext(other.Organization.Id);
        db.Devices.Add(device);
        db.DeviceCommands.Add(command);
        await db.SaveChangesAsync(Ct);
        return command.Id;
    }

    private sealed class World(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        public HttpClient Client { get; } = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<World> StartAsync(PostgresFixture postgres, GarageFixture garage)
        {
            var tenant = await postgres.TenantAsync(Role.Administrator);
            var app = await TestApi.StartAsync(
                connectionString: postgres.AppConnectionString,
                testAuth: true,
                configure: builder =>
                {
                    foreach (var (key, value) in garage.Settings())
                    {
                        builder.Configuration[key] = value;
                    }
                });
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

        public async Task<Guid> IssueAsync(Guid deviceId, object body)
        {
            using var response = await AsAsync("administrator", HttpMethod.Post, $"/api/v1/devices/{deviceId}/commands", body);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }

        /// <summary>Issues an <c>upload_logs</c> command and lets the device's check-in take it.</summary>
        public async Task<Guid> DeliveredCommandAsync(Device device, string token)
        {
            var id = await IssueAsync(device.Id, new { type = "upload_logs" });
            using var checkIn = await CheckInAsync(token, new { });
            Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
            Assert.Equal([id], (await checkIn.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()));
            return id;
        }

        public Task<HttpResponseMessage> CheckInAsync(string token, object body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, TestApi.DeviceHost + "/device/v1/check-in") { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request, Ct);
        }

        public Task<HttpResponseMessage> SendAsync(string? token, string path, HttpContent content)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, TestApi.DeviceHost + path) { Content = content };
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            return Client.SendAsync(request, Ct);
        }

        public Task<HttpResponseMessage> UploadAsync(string? token, Guid commandId, byte[] body, string? contentType = "application/gzip")
        {
            var content = new ByteArrayContent(body);
            if (contentType is not null)
            {
                content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            }

            return SendAsync(token, $"/device/v1/logs?commandId={commandId}", content);
        }

        /// <summary>A gzip-looking body of <paramref name="size"/> bytes produced on the fly, sent chunked (no Content-Length).</summary>
        public Task<HttpResponseMessage> UploadStreamAsync(string token, Guid commandId, long size)
        {
            var content = new StreamContent(new GeneratedStream(size));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/gzip");
            return SendAsync(token, $"/device/v1/logs?commandId={commandId}", content);
        }

        public async Task SetExpiryAsync(Guid commandId, DateTimeOffset expiresAt)
        {
            await using var db = Db();
            await db.Database.ExecuteSqlAsync($"UPDATE device_command SET expires_at = {expiresAt} WHERE id = {commandId}", Ct);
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

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }

    /// <summary>Not seekable and of no known length, so <c>HttpContent</c> cannot compute a Content-Length.</summary>
    private sealed class GeneratedStream(long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, length - _position);
            buffer[..n].Clear();
            for (var i = 0; i < n; i++)
            {
                // The gzip magic number at the start, zeros after.
                var at = _position + i;
                if (at < 2)
                {
                    buffer[i] = at == 0 ? (byte)0x1f : (byte)0x8b;
                }
            }

            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
