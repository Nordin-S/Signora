using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Signora.Api.Hosting;

namespace Signora.Api.Tests;

public sealed class HostRoutingTests
{
    private static void MapProbes(WebApplication app)
    {
        app.MapAppApi().MapGet("/probe", () => "app");
        app.MapDeviceApi().MapGet("/probe", () => "device");
    }

    [Theory]
    [InlineData(TestApi.AppHost, "/api/v1/probe", HttpStatusCode.OK)]
    [InlineData(TestApi.AppHost, "/device/v1/probe", HttpStatusCode.NotFound)]
    [InlineData(TestApi.DeviceHost, "/device/v1/probe", HttpStatusCode.OK)]
    [InlineData(TestApi.DeviceHost, "/api/v1/probe", HttpStatusCode.NotFound)]
    public async Task Route_groups_answer_on_their_own_host_only(string host, string path, HttpStatusCode expected)
    {
        await using var app = await TestApi.StartAsync(MapProbes, signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(host + path, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/v1/probe", "app")]
    [InlineData("/device/v1/probe", "device")]
    public async Task Development_accepts_localhost_for_both_groups(string path, string body)
    {
        await using var app = await TestApi.StartAsync(MapProbes, environment: "Development", configureHosts: false, signedIn: true);
        using var client = app.GetTestClient();
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync("http://localhost:5080" + path, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task Missing_host_names_fail_startup_outside_Development()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => TestApi.StartAsync(configureHosts: false, signedIn: true));

        Assert.Contains("Signora:Hosts:App", error.Message, StringComparison.Ordinal);
    }
}
