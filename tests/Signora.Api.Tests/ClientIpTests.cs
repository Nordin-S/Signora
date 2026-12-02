using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Signora.Api.Devices;
using Signora.Api.Hosting;

namespace Signora.Api.Tests;

/// <summary>The client IP is the header's only from a trusted proxy (api-spec.md §2; security.md B3, PAIR-6, PAIR-7, NET-1).</summary>
public sealed class ClientIpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<WebApplication> StartAsync(string connectionIp, params string[] trusted) => TestApi.StartAsync(
        map: app => app.MapGet("/ip", (HttpContext context) =>
            $"{HttpAuditActorSource.FromRequest(context).Ip}|{DeviceRateLimits.ClientIpKey(context)}").RequireHost("app.example.com"),
        connectionIp: connectionIp,
        configure: builder =>
        {
            for (var i = 0; i < trusted.Length; i++)
            {
                builder.Configuration[$"Signora:ForwardedHeaders:KnownNetworks:{i}"] = trusted[i];
            }
        });

    private static async Task<string> GetAsync(WebApplication app, string? header, string name = "CF-Connecting-IP")
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{TestApi.AppHost}/ip");
        if (header is not null)
        {
            request.Headers.Add(name, header);
        }

        using var response = await client.SendAsync(request, Ct);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    [Fact]
    public async Task An_untrusted_connection_is_keyed_and_audited_by_its_own_address()
    {
        // No trusted network at all: the header is ignored.
        await using var none = await StartAsync("198.51.100.9");
        Assert.Equal("198.51.100.9|198.51.100.9", await GetAsync(none, "203.0.113.7"));

        // A trusted network the connection is not in: the same.
        await using var other = await StartAsync("198.51.100.9", "10.0.0.0/24");
        Assert.Equal("198.51.100.9|198.51.100.9", await GetAsync(other, "203.0.113.7"));
    }

    [Fact]
    public async Task A_trusted_proxy_connection_uses_the_header()
    {
        await using var app = await StartAsync("10.0.0.2", "10.0.0.0/24");

        Assert.Equal("203.0.113.7|203.0.113.7", await GetAsync(app, "203.0.113.7"));
        Assert.Equal("2001:db8::1|2001:db8::/64", await GetAsync(app, "2001:db8::1"));
    }

    [Fact]
    public async Task A_trusted_proxy_without_a_usable_header_leaves_its_own_address()
    {
        await using var app = await StartAsync("10.0.0.2", "10.0.0.0/24");

        Assert.Equal("10.0.0.2|10.0.0.2", await GetAsync(app, null));
        Assert.Equal("10.0.0.2|10.0.0.2", await GetAsync(app, "not an ip"));
    }

    [Fact]
    public async Task Only_the_configured_header_counts()
    {
        await using var app = await StartAsync("10.0.0.2", "10.0.0.0/24");

        Assert.Equal("10.0.0.2|10.0.0.2", await GetAsync(app, "203.0.113.7", "X-Forwarded-For"));
    }

    [Fact]
    public async Task Blank_networks_are_ignored_and_an_invalid_one_fails_startup()
    {
        await using var blank = await StartAsync("198.51.100.9", "", " ");
        Assert.Equal("198.51.100.9|198.51.100.9", await GetAsync(blank, "203.0.113.7"));

        await Assert.ThrowsAnyAsync<Exception>(() => StartAsync("198.51.100.9", "not a cidr"));
    }

    [Theory]
    [InlineData("Production", false, true)]
    [InlineData("Production", true, false)]
    [InlineData("Development", false, false)]
    public async Task Production_without_a_trusted_network_warns_at_startup(string environment, bool trusted, bool warns)
    {
        var logs = new List<string>();
        await using var app = await TestApi.StartAsync(
            environment: environment,
            configure: b =>
            {
                b.Logging.AddProvider(new ListLoggerProvider(logs));
                if (trusted)
                {
                    b.Configuration["Signora:ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/24";
                }
            });

        Assert.Equal(warns, logs.Any(m => m.Contains("No trusted proxy network", StringComparison.Ordinal)));
    }

    private sealed class ListLoggerProvider(List<string> messages) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(messages);

        public void Dispose()
        {
        }

        private sealed class Logger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (messages)
                {
                    messages.Add(formatter(state, exception));
                }
            }
        }
    }

    [Fact]
    public async Task The_header_name_is_configurable()
    {
        await using var app = await TestApi.StartAsync(
            map: a => a.MapGet("/ip", (HttpContext context) => HttpAuditActorSource.ClientIp(context)!.ToString()).RequireHost("app.example.com"),
            connectionIp: "10.0.0.2",
            configure: b =>
            {
                b.Configuration["Signora:ForwardedHeaders:Header"] = "X-Real-IP";
                b.Configuration["Signora:ForwardedHeaders:KnownNetworks:0"] = "10.0.0.0/24";
            });

        Assert.Equal("203.0.113.7", await GetAsync(app, "203.0.113.7", "X-Real-IP"));
        Assert.Equal("10.0.0.2", await GetAsync(app, "203.0.113.7", "CF-Connecting-IP"));
    }
}
