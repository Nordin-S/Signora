using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Signora.Api.Auth;
using Signora.Api.Hosting;
using Signora.Core.Organizations;

namespace Signora.Api.Tests.Auth;

/// <summary>Role policies, antiforgery and return URLs, without an IdP (api-spec.md §3).</summary>
public sealed class AuthorizationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("viewer", HttpStatusCode.Forbidden)]
    [InlineData("editor", HttpStatusCode.Forbidden)]
    [InlineData("administrator", HttpStatusCode.OK)]
    [InlineData("owner", HttpStatusCode.OK)]
    [InlineData("superuser", HttpStatusCode.Forbidden)]
    public async Task Roles_are_cumulative(string role, HttpStatusCode expected)
    {
        await using var app = await TestApi.StartAsync(
            app => app.MapAppApi().MapGet("/admin-probe", () => "ok").RequireMinimumRole(Role.Administrator),
            signedIn: true);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, TestApi.AppHost + "/api/v1/admin-probe");
        request.Headers.Add(TestAuth.RoleHeader, role);

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Every_management_endpoint_needs_a_role()
    {
        await using var app = await TestApi.StartAsync(app => app.MapAppApi().MapGet("/probe", () => "ok"), signedIn: true);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, TestApi.AppHost + "/api/v1/probe");
        request.Headers.Add(TestAuth.RoleHeader, "superuser");

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Unsafe_methods_without_the_antiforgery_header_get_400(string method)
    {
        await using var app = await TestApi.StartAsync(
            app => app.MapAppApi().MapMethods("/probe", [method], () => "ok"),
            signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), TestApi.AppHost + "/api/v1/probe"), Ct);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>(Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("antiforgery_failed", problem?["code"].ToString());
    }

    [Fact]
    public async Task Auth_endpoints_answer_on_the_app_host_only()
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(TestApi.DeviceHost + "/auth/login", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("/", "/")]
    [InlineData("/devices", "/devices")]
    [InlineData("/devices?status=offline#top", "/devices?status=offline#top")]
    [InlineData("devices", "/")]
    [InlineData("//evil.example.com/x", "/")]
    [InlineData("/\\evil.example.com", "/")]
    [InlineData("https://evil.example.com/", "/")]
    [InlineData("/devices\r\nSet-Cookie: x=y", "/")]
    [InlineData("/auth/login?returnUrl=/", "/")]
    [InlineData("/AUTH", "/")]
    [InlineData("/authors", "/authors")]
    public void Return_urls_stay_on_the_site(string? returnUrl, string expected)
    {
        Assert.Equal(expected, AuthEndpoints.LocalReturnUrl(returnUrl));
    }

    [Theory]
    [InlineData(null, "/no-access")]
    [InlineData("/", "/no-access")]
    [InlineData("/devices/claim", "/no-access?returnUrl=%2Fdevices%2Fclaim")]
    [InlineData("/devices?status=offline", "/no-access?returnUrl=%2Fdevices%3Fstatus%3Doffline")]
    [InlineData("//evil.example.com/x", "/no-access")]
    [InlineData("/\\evil.example.com", "/no-access")]
    [InlineData("https://evil.example.com/", "/no-access")]
    [InlineData("/auth/login?returnUrl=/", "/no-access")]
    [InlineData("/devices\r\nSet-Cookie: x=y", "/no-access")]
    public void The_no_access_redirect_carries_only_a_local_return_url(string? returnUrl, string expected)
    {
        Assert.Equal(expected, Login.NoAccessUrl(returnUrl));
    }

    [Fact]
    public async Task Logout_ends_the_session_even_when_the_idp_is_unreachable()
    {
        await using var app = await TestApi.StartAsync(signedIn: true, configure: builder =>
        {
            // Nothing listens on port 1: the end-session metadata cannot be fetched.
            builder.Configuration["Oidc:Authority"] = "http://127.0.0.1:1/default";
            builder.Services.PostConfigure<OpenIdConnectOptions>(AuthSetup.OidcScheme, o => o.RequireHttpsMetadata = false);
        });
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, TestApi.AppHost + "/auth/logout");
        TestAuth.AddAntiforgery(request, app, TestApi.SignedInUser);

        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(AuthSetup.SignedOutPath, response.Headers.Location?.ToString());
        var deleted = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(AuthSetup.SessionCookie + "=", StringComparison.Ordinal));
        Assert.Contains("expires=Thu, 01 Jan 1970", deleted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Logout_without_a_session_just_returns_to_the_spa()
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.PostAsync(TestApi.AppHost + "/auth/logout", null, Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(AuthSetup.SignedOutPath, response.Headers.Location?.ToString());
    }
}
