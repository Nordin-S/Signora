using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Signora.Api.Tests;

/// <summary>Smoke test of the real Program (Development environment, localhost accepted).</summary>
public sealed class ProgramTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Healthz_returns_200_ok()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/healthz", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
}
