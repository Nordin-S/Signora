using System.Net;
using Microsoft.AspNetCore.TestHost;

namespace Signora.Api.Tests;

public sealed class HealthTests
{
    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Health_endpoints_answer_on_8081_only(string path)
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();
        var ct = TestContext.Current.CancellationToken;

        using var internalPort = await client.GetAsync($"{TestApi.AppHost}:8081{path}", ct);
        using var publicPort = await client.GetAsync($"{TestApi.AppHost}:8080{path}", ct);

        // Ready is 503 here, because the test database is unreachable; it still answers on 8081.
        Assert.NotEqual(HttpStatusCode.NotFound, internalPort.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, publicPort.StatusCode);
    }

    [Fact]
    public async Task Live_ignores_the_database_and_ready_requires_it()
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();
        var ct = TestContext.Current.CancellationToken;

        using var live = await client.GetAsync($"{TestApi.AppHost}:8081/health/live", ct);
        using var ready = await client.GetAsync($"{TestApi.AppHost}:8081/health/ready", ct);

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("Healthy", await live.Content.ReadAsStringAsync(ct));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync(ct));
    }

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/api/v1/anything")]
    public async Task Nothing_else_is_served_on_the_health_port(string path)
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync($"{TestApi.AppHost}:8081{path}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Healthz_is_public_on_the_app_host_only()
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();
        var ct = TestContext.Current.CancellationToken;

        using var appHost = await client.GetAsync($"{TestApi.AppHost}/healthz", ct);
        using var deviceHost = await client.GetAsync($"{TestApi.DeviceHost}/healthz", ct);

        Assert.Equal(HttpStatusCode.OK, appHost.StatusCode);
        Assert.Equal("ok", await appHost.Content.ReadAsStringAsync(ct));
        Assert.Equal(HttpStatusCode.NotFound, deviceHost.StatusCode);
    }
}
