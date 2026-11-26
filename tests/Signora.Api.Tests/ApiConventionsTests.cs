using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;

namespace Signora.Api.Tests;

public sealed class ApiConventionsTests
{
    [Theory]
    [InlineData("/api/v1/organization")]
    [InlineData("/api/v1/no-such-route")]
    public async Task Without_a_tenant_any_app_api_request_is_401_before_routing(string path)
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();
        var ct = TestContext.Current.CancellationToken;

        using var response = await client.GetAsync(TestApi.AppHost + path, ct);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>(ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthenticated", problem?["code"].ToString());
    }

    [Fact]
    public async Task Api_responses_are_private_no_cache()
    {
        await using var app = await TestApi.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(TestApi.AppHost + "/api/v1/organization", TestContext.Current.CancellationToken);

        // The dashboard API may be compressed; only device responses are no-transform (#165).
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true, NoTransform: false });
    }
}
