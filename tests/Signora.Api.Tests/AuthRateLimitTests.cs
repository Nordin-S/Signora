using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Signora.Api.Tests;

/// <summary><c>/auth/*</c> is limited per client IP (api-spec.md §7).</summary>
public sealed class AuthRateLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<WebApplication> StartAsync(string environment = "Production", string? limit = null) => TestApi.StartAsync(
        map: app =>
        {
            app.MapGet("/auth/probe", () => "ok").RequireHost("app.example.com");
            app.MapPost("/auth/probe", () => "ok").RequireHost("app.example.com");
            app.MapGet("/other", () => "ok").RequireHost("app.example.com");
        },
        environment: environment,
        behindProxy: true,
        configure: b =>
        {
            if (limit is not null)
            {
                b.Configuration["Signora:RateLimits:AuthPerMinute"] = limit;
            }
        });

    private static async Task<HttpResponseMessage> SendAsync(WebApplication app, string clientIp, string path = "/auth/probe", string method = "GET")
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), TestApi.AppHost + path);
        request.Headers.Add("CF-Connecting-IP", clientIp);
        return await client.SendAsync(request, Ct);
    }

    private static int RetryAfter(HttpResponseMessage response) =>
        int.Parse(response.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture);

    [Fact]
    public async Task The_31st_navigation_from_one_IP_in_a_minute_goes_to_the_signed_out_page_and_another_IP_is_not_limited()
    {
        await using var app = await StartAsync();

        for (var i = 1; i <= 30; i++)
        {
            using var ok = await SendAsync(app, "203.0.113.7");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await SendAsync(app, "203.0.113.7");
        Assert.Equal(HttpStatusCode.Redirect, limited.StatusCode);
        Assert.Equal("/signed-out?error=rate_limited", limited.Headers.Location?.ToString());
        Assert.True(RetryAfter(limited) >= 1);

        using var other = await SendAsync(app, "203.0.113.8");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task A_limited_POST_gets_429_rate_limited_with_Retry_After()
    {
        await using var app = await StartAsync();
        for (var i = 1; i <= 30; i++)
        {
            using var ok = await SendAsync(app, "203.0.113.7", method: "POST");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await SendAsync(app, "203.0.113.7", method: "POST");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(RetryAfter(limited) >= 1);
        Assert.Contains("rate_limited", await limited.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_paths_do_not_count()
    {
        await using var app = await StartAsync();

        for (var i = 1; i <= 40; i++)
        {
            using var ok = await SendAsync(app, "203.0.113.7", "/other");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
    }

    [Fact]
    public async Task Only_Development_reads_the_override()
    {
        await using var development = await StartAsync("Development", "2");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(development, "203.0.113.7")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(development, "203.0.113.7")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await SendAsync(development, "203.0.113.7")).StatusCode);

        await using var production = await StartAsync("Production", "2");
        for (var i = 1; i <= 30; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(production, "203.0.113.7")).StatusCode);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("many")]
    public async Task A_bad_override_stops_startup(string limit)
    {
        await Assert.ThrowsAnyAsync<Exception>(() => StartAsync("Development", limit));
    }
}
