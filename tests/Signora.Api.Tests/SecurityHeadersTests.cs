using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Signora.Api.Hosting;

namespace Signora.Api.Tests;

/// <summary>Threat WEB-3 (security.md, gap G13): api-spec.md §2, "Security headers" and "Caching".</summary>
public sealed class SecurityHeadersTests
{
    private const string StorageUrl = "https://account.r2.cloudflarestorage.com";

    /// <summary>The policy for <see cref="TestApi"/>'s IdP and <see cref="StorageUrl"/>.</summary>
    private const string ExpectedPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
        + "img-src 'self' blob: https://account.r2.cloudflarestorage.com; "
        + "media-src 'self' blob: https://account.r2.cloudflarestorage.com; "
        + "connect-src 'self' https://account.r2.cloudflarestorage.com; "
        + "frame-ancestors 'none'; base-uri 'none'; form-action 'self' https://idp.example.com";

    private const string IndexHtml = "<!doctype html><title>Signora</title><div id=\"root\"></div>";

    /// <summary>A stand-in for the Vite build: index.html and one hashed asset.</summary>
    private static readonly Lazy<string> WebRoot = new(() =>
    {
        var root = Path.Combine(AppContext.BaseDirectory, "spa-wwwroot");
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        File.WriteAllText(Path.Combine(root, "index.html"), IndexHtml);
        File.WriteAllText(Path.Combine(root, "assets", "index-Cx3d9a1F.js"), "console.log('signora')");
        return root;
    });

    private static Task<WebApplication> StartAsync() => TestApi.StartAsync(
        app =>
        {
            app.MapAppApi().MapGet("/probe", () => "app");
            app.MapDeviceApi().MapGet("/probe", () => "device");
            app.MapGet("/throws", string () => throw new InvalidOperationException("boom"))
                .RequireHost("app.example.com");
        },
        signedIn: true,
        configure: builder => builder.Configuration["Storage:ServiceUrl"] = StorageUrl,
        webRoot: WebRoot.Value);

    [Theory]
    [InlineData(TestApi.AppHost + "/api/v1/probe", HttpStatusCode.OK)]
    [InlineData(TestApi.DeviceHost + "/device/v1/probe", HttpStatusCode.OK)]
    [InlineData(TestApi.AppHost + "/api/v1/missing", HttpStatusCode.NotFound)]
    [InlineData(TestApi.AppHost + "/throws", HttpStatusCode.InternalServerError)]
    [InlineData(TestApi.AppHost + ":8081/health/live", HttpStatusCode.OK)]
    public async Task Every_response_carries_the_headers_and_only_HTML_the_policy(string url, HttpStatusCode status)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);

        Assert.Equal(status, response.StatusCode);
        AssertCommonHeaders(response);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/devices/claim")]
    [InlineData("/signed-out")]
    public async Task The_SPA_is_served_with_the_policy_and_revalidated(string path)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync(TestApi.AppHost + path, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(IndexHtml, await response.Content.ReadAsStringAsync(ct));
        AssertCommonHeaders(response);
        Assert.Equal(ExpectedPolicy, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Hashed_assets_are_immutable()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(TestApi.AppHost + "/assets/index-Cx3d9a1F.js", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertCommonHeaders(response);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData(TestApi.AppHost + "/api/v1/missing")]
    [InlineData(TestApi.AppHost + "/API/V1/missing")]
    [InlineData(TestApi.AppHost + "/api")]
    [InlineData(TestApi.AppHost + "/device/v1/missing")]
    [InlineData(TestApi.AppHost + "/auth/missing")]
    [InlineData(TestApi.AppHost + "/health/live")]
    [InlineData(TestApi.AppHost + "/assets/missing.js")]
    [InlineData(TestApi.DeviceHost + "/")]
    [InlineData(TestApi.DeviceHost + "/index.html")]
    [InlineData(TestApi.DeviceHost + "/assets/index-Cx3d9a1F.js")]
    public async Task Server_paths_and_the_device_host_never_get_the_SPA(string url)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Without_a_build_SPA_paths_are_not_found()
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(TestApi.AppHost + "/devices", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        AssertCommonHeaders(response);
    }

    [Theory]
    [InlineData(null, null, null, "")]
    [InlineData("http://localhost:9000", "true", null, " http://localhost:9000")]
    [InlineData("https://account.r2.cloudflarestorage.com/", null, null, " https://account.r2.cloudflarestorage.com")]
    [InlineData("https://account.r2.cloudflarestorage.com", "false", "media", " https://media.account.r2.cloudflarestorage.com")]
    public void The_policy_takes_the_storage_and_IdP_origins_from_configuration(
        string? serviceUrl, string? forcePathStyle, string? bucket, string storage)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Oidc:Authority"] = "http://localhost:8090/default",
            ["Storage:ServiceUrl"] = serviceUrl,
            ["Storage:ForcePathStyle"] = forcePathStyle,
            ["Storage:Bucket"] = bucket,
        }).Build();

        var policy = SecurityHeaders.ContentSecurityPolicy(configuration);

        Assert.Equal(
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
            + $"img-src 'self' blob:{storage}; media-src 'self' blob:{storage}; connect-src 'self'{storage}; "
            + "frame-ancestors 'none'; base-uri 'none'; form-action 'self' http://localhost:8090",
            policy);
    }

    private static void AssertCommonHeaders(HttpResponseMessage response)
    {
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
    }
}
