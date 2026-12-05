using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Signora.Api.Devices;
using Signora.Api.Hosting;

namespace Signora.Api.Tests;

/// <summary><c>/api/v1/*</c> is limited per user (api-spec.md §7, security.md WEB-9).</summary>
public sealed class ApiUserRateLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<WebApplication> StartAsync(string environment = "Production", string? limit = null) => TestApi.StartAsync(
        map: app =>
        {
            app.MapAppApi().MapGet("/probe", () => "ok");
            app.MapAppApi().MapGet("/own-policy", () => "ok").RequireRateLimiting(ClaimRateLimit.Policy);
            app.MapDeviceApi().MapGet("/probe", () => "ok");
        },
        environment: environment,
        testAuth: true,
        configure: b =>
        {
            if (limit is not null)
            {
                b.Configuration[ApiUserRateLimit.ConfigKey] = limit;
            }
        });

    private static async Task<HttpResponseMessage> GetAsync(WebApplication app, Guid? user, string path = TestApi.AppHost + "/api/v1/probe")
    {
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (user is { } id)
        {
            TestAuth.SignIn(request.Headers, id, TestApi.SignedInOrganization);
        }

        return await client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task The_601st_request_of_a_user_in_a_minute_is_429_rate_limited_with_Retry_After_and_another_user_is_not_limited()
    {
        await using var app = await StartAsync();
        var userA = Guid.CreateVersion7();

        for (var i = 1; i <= ApiUserRateLimit.PerMinute; i++)
        {
            using var ok = await GetAsync(app, userA);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await GetAsync(app, userA);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta >= TimeSpan.FromSeconds(1));
        Assert.Equal("rate_limited", (await limited.Content.ReadFromJsonAsync<Dictionary<string, object>>(Ct))?["code"].ToString());

        using var userB = await GetAsync(app, Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.OK, userB.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_requests_are_401_and_do_not_use_up_anyones_limit()
    {
        await using var app = await StartAsync(limit: null);
        var user = Guid.CreateVersion7();

        for (var i = 0; i < ApiUserRateLimit.PerMinute + 5; i++)
        {
            using var anonymous = await GetAsync(app, null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        using var ok = await GetAsync(app, user);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task The_device_API_is_not_counted_against_the_user_limit()
    {
        await using var app = await StartAsync(environment: "Development", limit: "2");
        var user = Guid.CreateVersion7();

        for (var i = 0; i < 5; i++)
        {
            using var response = await GetAsync(app, user, TestApi.DeviceHost + "/device/v1/probe");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        using var ok = await GetAsync(app, user);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task An_endpoint_with_its_own_policy_is_not_counted_by_the_user_limit()
    {
        await using var app = await StartAsync(environment: "Development", limit: "2");
        var user = Guid.CreateVersion7();

        for (var i = 0; i < 5; i++)
        {
            using var response = await GetAsync(app, user, TestApi.AppHost + "/api/v1/own-policy");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var counted = await GetAsync(app, user);
        Assert.Equal(HttpStatusCode.OK, counted.StatusCode);
    }

    [Fact]
    public async Task Development_can_lower_the_limit_and_other_environments_ignore_it()
    {
        await using var development = await StartAsync(environment: "Development", limit: "2");
        var user = Guid.CreateVersion7();
        for (var i = 0; i < 2; i++)
        {
            using var ok = await GetAsync(development, user);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await GetAsync(development, user);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        await using var production = await StartAsync(limit: "2");
        for (var i = 0; i < 3; i++)
        {
            using var ok = await GetAsync(production, user);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("many")]
    public async Task A_bad_Development_value_stops_startup(string limit) =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(environment: "Development", limit: limit));
}
