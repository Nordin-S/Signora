using System.Net;
using System.Net.Http.Json;

namespace Signora.Api.Tests.CrossTenant;

/// <summary>
/// Every management endpoint, registered here as it is written (database-schema.md §3, step 5).
/// A case calls the endpoint as a member of org A with org B's IDs in the path. By default it must
/// answer 404; an endpoint without IDs (the session's own organization) asserts instead that it
/// shows A and never B. <see cref="CrossTenantTests.Every_management_endpoint_is_registered"/>
/// fails for an endpoint missing from this list.
/// </summary>
internal static class CrossTenantEndpoints
{
    public static readonly CrossTenantCase[] All =
    [
        new("GET", "/api/v1/me", _ => "/api/v1/me", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Me>(ct);
            Assert.Equal(world.A.OrganizationId, body?.Organization.Id);
            Assert.Equal(world.A.UserId, body?.User.Id);
        }),
        new("GET", "/api/v1/organization", _ => "/api/v1/organization", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<IdOnly>(ct);
            Assert.Equal(world.A.OrganizationId, body?.Id);
        }),
    ];

    public static CrossTenantCase Find(string name) => All.Single(c => c.Name == name);

    private sealed record IdOnly(Guid Id);

    private sealed record Me(IdOnly User, IdOnly Organization);
}

/// <param name="Method">HTTP method.</param>
/// <param name="Route">The route pattern as mapped, e.g. <c>/api/v1/members/{id}</c>.</param>
/// <param name="Path">The request path, filled with org B's IDs.</param>
/// <param name="Check">Assertion on A's response; null means "404".</param>
internal sealed record CrossTenantCase(
    string Method,
    string Route,
    Func<CrossTenantWorld, string> Path,
    Func<HttpResponseMessage, CrossTenantWorld, CancellationToken, Task>? Check = null)
{
    public string Name => $"{Method} {Route}";
}

/// <summary>Two organizations, each with an owner.</summary>
internal sealed record CrossTenantWorld(CrossTenantWorld.Tenant A, CrossTenantWorld.Tenant B)
{
    internal sealed record Tenant(Guid OrganizationId, Guid UserId, Guid MembershipId);
}
