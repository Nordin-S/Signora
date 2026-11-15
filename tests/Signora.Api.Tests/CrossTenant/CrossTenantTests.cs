using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.CrossTenant;

public sealed class CrossTenantTests(PostgresFixture postgres)
{
    public static TheoryData<string> Cases => [.. CrossTenantEndpoints.All.Select(c => c.Name)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_member_of_org_A_cannot_reach_org_B(string name)
    {
        var endpoint = CrossTenantEndpoints.Find(name);
        var world = await SeedAsync();
        await using var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
        using var client = app.GetTestClient();

        using var request = new HttpRequestMessage(new HttpMethod(endpoint.Method), TestApi.AppHost + endpoint.Path(world));
        TestAuth.SignIn(request.Headers, world.A.UserId, world.A.OrganizationId);
        using var response = await client.SendAsync(request, Ct);

        if (endpoint.Check is null)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        else
        {
            await endpoint.Check(response, world, Ct);
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Without_a_tenant_every_management_endpoint_is_401(string name)
    {
        var endpoint = CrossTenantEndpoints.Find(name);
        var world = await SeedAsync();
        await using var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
        using var client = app.GetTestClient();

        using var request = new HttpRequestMessage(new HttpMethod(endpoint.Method), TestApi.AppHost + endpoint.Path(world));
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Every_management_endpoint_is_registered()
    {
        await using var app = await TestApi.StartAsync();

        var mapped = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/v1", StringComparison.Ordinal) == true)
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"])
                .Select(method => $"{method} {e.RoutePattern.RawText}"))
            .Order();

        Assert.Equal(CrossTenantEndpoints.All.Select(c => c.Name).Order(), mapped);
    }

    private async Task<CrossTenantWorld> SeedAsync() => new(await SeedTenantAsync(), await SeedTenantAsync());

    private async Task<CrossTenantWorld.Tenant> SeedTenantAsync()
    {
        var organization = new Organization { Name = "Tenant " + Guid.CreateVersion7().ToString()[..8] };
        var owner = new AppUser { Email = $"{Guid.CreateVersion7()}@example.com" };
        await using (var db = postgres.CreateContext())
        {
            db.AddRange(organization, owner);
            await db.SaveChangesAsync(Ct);
        }

        var membership = new Membership { UserId = owner.Id, Role = Role.Owner };
        await using (var db = postgres.CreateContext(organization.Id))
        {
            db.Memberships.Add(membership);
            await db.SaveChangesAsync(Ct);
        }

        return new CrossTenantWorld.Tenant(organization.Id, owner.Id, membership.Id);
    }
}
