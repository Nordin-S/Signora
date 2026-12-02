using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Signora.Api.Tests;

/// <summary><c>/auth/*</c> is limited per client IP (api-spec.md §7).</summary>
public sealed class AuthRateLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<WebApplication> StartAsync() => TestApi.StartAsync(
        map: app => app.MapGet("/auth/probe", () => "ok").RequireHost("app.example.com"),
        behindProxy: true);

    private static async Task<HttpResponseMessage> GetAsync(WebApplication app, string clientIp, string path = "/auth/probe")
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, TestApi.AppHost + path);
        request.Headers.Add("CF-Connecting-IP", clientIp);
        return await client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task The_31st_request_from_one_IP_in_a_minute_is_limited_and_another_IP_is_not()
    {
        await using var app = await StartAsync();

        for (var i = 1; i <= 30; i++)
        {
            using var ok = await GetAsync(app, "203.0.113.7");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await GetAsync(app, "203.0.113.7");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(int.Parse(limited.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) >= 1);
        Assert.Contains("rate_limited", await limited.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        using var other = await GetAsync(app, "203.0.113.8");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task Other_paths_do_not_count()
    {
        await using var app = await TestApi.StartAsync(
            map: a => a.MapGet("/healthz-probe", () => "ok").RequireHost("app.example.com"),
            behindProxy: true);

        for (var i = 1; i <= 40; i++)
        {
            using var ok = await GetAsync(app, "203.0.113.7", "/healthz-probe");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
    }
}
