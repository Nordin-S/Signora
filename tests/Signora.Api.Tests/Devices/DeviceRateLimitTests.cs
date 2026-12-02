using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Api.Devices;
using Signora.Api.Hosting;
using Signora.Testing;
using static Signora.Api.Tests.Devices.PairingTests;

namespace Signora.Api.Tests.Devices;

/// <summary>Device API rate limits, their audit and log hygiene (api-spec.md §6, §7; security.md PAIR-6, PAIR-7, PAIR-12, TOK-5, TOK-7).</summary>
public sealed class DeviceRateLimitTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A client from its own documentation-range /64 (limits and audit windows key on the /64), so
    /// audit rows of other tests never match. <paramref name="host"/> picks the address within it.
    /// </summary>
    private static (HttpClient Client, IPAddress Ip) ClientFrom(WebApplication app, string? prefix = null, int host = 1)
    {
        prefix ??= NewPrefix();
        var ip = IPAddress.Parse($"{prefix}::{host:x}");
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("CF-Connecting-IP", ip.ToString());
        return (client, ip);
    }

    /// <summary>A random /64 in 2001:db8::/32.</summary>
    private static string NewPrefix() =>
        "2001:db8:" + string.Join(':', Guid.NewGuid().ToString("N").Chunk(4).Take(2).Select(c => new string(c)));

    /// <summary>Review fix: one client usually holds a whole IPv6 /64, so the limits key on the /64.</summary>
    [Fact]
    public async Task Addresses_in_one_IPv6_64_share_a_limit_and_an_audit_window()
    {
        await using var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, behindProxy: true);
        var prefix = NewPrefix();

        // Rotating through the /64: 30 hosts use up the burst, the 31st and 32nd are limited.
        var statuses = new List<HttpStatusCode>();
        var ips = new List<IPAddress>();
        for (var host = 1; host <= 32; host++)
        {
            var (client, ip) = ClientFrom(app, prefix, host);
            using var _client = client;
            using var response = await new TestDevice().PairAsync(client);
            statuses.Add(response.StatusCode);
            ips.Add(ip);
        }

        Assert.Equal(30, statuses.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(2, statuses.Count(s => s == HttpStatusCode.TooManyRequests));

        // Another /64 is unaffected.
        var (other, _) = ClientFrom(app);
        using (other)
        {
            using var response = await new TestDevice().PairAsync(other);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        await using var db = postgres.CreateContext();
        var rows = await db.AuditLog.IgnoreQueryFilters()
            .Where(a => a.Action == "device.pairing_rejected" && a.Ip != null && ips.Contains(a.Ip))
            .ToListAsync(Ct);
        Assert.Single(rows);
    }

    /// <summary>Review fix: every device request is limited per IP before authentication.</summary>
    [Fact]
    public async Task Bogus_bearer_tokens_are_limited_per_IP_before_authentication()
    {
        await using var app = await TestApi.StartAsync(
            map: a => a.MapDeviceApi().RequireDeviceToken().MapGet("/probe", () => "ok"),
            connectionString: postgres.AppConnectionString, behindProxy: true);
        var (client, _) = ClientFrom(app);
        using var _client = client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

        var statuses = new ConcurrentBag<HttpStatusCode>();
        // Small batches: each well-formed token costs a lookup, and the test database is shared.
        foreach (var batch in Enumerable.Range(0, DeviceRateLimits.DeviceHostPerIpPerMinute + 10).Chunk(10))
        {
            await Task.WhenAll(batch.Select(async _ =>
            {
                using var response = await client.GetAsync(TestApi.DeviceHost + "/device/v1/probe", Ct);
                statuses.Add(response.StatusCode);
            }));
        }

        Assert.Equal(DeviceRateLimits.DeviceHostPerIpPerMinute, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(10, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
    }

    /// <summary>PAIR-6/7: a site with 25 unclaimed screens behind one NAT pairs and polls for a minute.</summary>
    [Fact]
    public async Task Twenty_five_unclaimed_screens_behind_one_IP_are_not_limited()
    {
        await using var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, behindProxy: true);
        var (client, _) = ClientFrom(app);
        using var _client = client;
        var devices = Enumerable.Range(0, 25).Select(_ => new TestDevice()).ToList();

        foreach (var device in devices)
        {
            using var paired = await device.PairAsync(client);
            Assert.Equal(HttpStatusCode.Created, paired.StatusCode);
        }

        // A minute of polling: challenge + token every 5 s, per screen.
        for (var poll = 0; poll < 12; poll++)
        {
            await Task.WhenAll(devices.Select(async device =>
            {
                using var response = await device.TokenAsync(client);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            }));
        }
    }

    /// <summary>PAIR-12: a burst beyond the limit gets 429s and one audit row for the IP.</summary>
    [Fact]
    public async Task Pairing_beyond_the_burst_is_429_and_audited_once()
    {
        await using var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, behindProxy: true);
        var (client, ip) = ClientFrom(app);
        using var _client = client;

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 33; i++)
        {
            using var response = await new TestDevice().PairAsync(client);
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                Assert.Equal("rate_limited", await ProblemCodeAsync(response));
                Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
            }
        }

        Assert.Equal(30, statuses.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(3, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
        await using var db = postgres.CreateContext();
        var rows = await db.AuditLog.IgnoreQueryFilters()
            .Where(a => a.Action == "device.pairing_rejected" && a.Ip == ip)
            .ToListAsync(Ct);
        var row = Assert.Single(rows);
        Assert.Null(row.OrganizationId);
        Assert.Equal(Core.Audit.ActorType.Device, row.ActorType);
    }

    [Fact]
    public async Task Token_requests_are_limited_per_key_fingerprint()
    {
        await using var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, behindProxy: true);
        var (client, _) = ClientFrom(app);
        using var _client = client;
        var device = new TestDevice();
        using (var paired = await device.PairAsync(client))
        {
            Assert.Equal(HttpStatusCode.Created, paired.StatusCode);
        }

        for (var i = 0; i < DeviceRateLimits.TokenPerKeyPerMinute; i++)
        {
            using var pending = await device.TokenAsync(client);
            Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        }

        using var limited = await device.TokenAsync(client);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("rate_limited", await ProblemCodeAsync(limited));
        Assert.NotNull(limited.Headers.RetryAfter);

        // Another key from the same IP is unaffected.
        var other = new TestDevice();
        using var unknown = await other.TokenAsync(client);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
    }

    /// <summary>Codes, tokens and keys never reach the logs (technical-blueprint §6, TOK-5).</summary>
    [Fact]
    public async Task Codes_tokens_and_keys_are_not_logged()
    {
        var logs = new CapturingLoggerProvider();
        var tenant = await postgres.TenantAsync();
        await using var app = await TestApi.StartAsync(
            map: a => a.MapDeviceApi().RequireDeviceToken().MapGet("/probe", () => "ok"),
            connectionString: postgres.AppConnectionString, behindProxy: true,
            configure: b =>
            {
                b.Logging.AddProvider(logs);
                b.Logging.SetMinimumLevel(LogLevel.Trace);
                b.Logging.AddFilter((_, _) => true);
            });
        var (client, _) = ClientFrom(app);
        using var _client = client;

        var unclaimed = new TestDevice();
        using var paired = await unclaimed.PairAsync(client);
        var code = await TestDevice.CodeAsync(paired);
        using var pending = await unclaimed.TokenAsync(client);

        var claimed = new TestDevice();
        await claimed.ClaimAsync(postgres, tenant.Organization.Id);
        using var issued = await claimed.TokenAsync(client);
        var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Get, TestApi.DeviceHost + "/device/v1/probe");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var probe = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);

        Assert.NotEmpty(logs.Messages);
        Assert.Contains(logs.Messages, m => m.Contains(code[..2] + "******", StringComparison.Ordinal));
        foreach (var secret in new[] { code, token, unclaimed.PublicKeyText, claimed.PublicKeyText })
        {
            Assert.DoesNotContain(logs.Messages, m => m.Contains(secret, StringComparison.Ordinal));
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(Messages);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                messages.Enqueue("scope: " + state);
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                messages.Enqueue($"{formatter(state, exception)} {exception}");
        }
    }
}
