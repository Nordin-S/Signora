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
        new("GET", "/api/v1/devices", _ => "/api/v1/devices", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Page>(ct);
            Assert.Equal([world.A.DeviceId], body?.Items.Select(i => i.Id));
        }),
        new("POST", "/api/v1/devices", _ => "/api/v1/devices", async (response, world, ct) =>
        {
            // There is no organization to pass: the device lands in A.
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<IdOnly>(ct);
            Assert.NotEqual(world.B.DeviceId, body?.Id);
        }, _ => new { name = "Created by A" }),
        new("GET", "/api/v1/devices/{id:guid}", w => $"/api/v1/devices/{w.B.DeviceId}"),
        new("PATCH", "/api/v1/devices/{id:guid}", w => $"/api/v1/devices/{w.B.DeviceId}", Body: _ => new { name = "Taken" }),
        // B's pending device with a valid open code: the device is not found, the code stays open.
        new("POST", "/api/v1/devices/claim", _ => "/api/v1/devices/claim", Body: w => new { code = w.PairingCode, deviceId = w.B.DeviceId }),
        new("POST", "/api/v1/devices/{id:guid}/revoke", w => $"/api/v1/devices/{w.B.DeviceId}/revoke"),
    ];

    public static CrossTenantCase Find(string name) => All.Single(c => c.Name == name);

    private sealed record IdOnly(Guid Id);

    private sealed record Me(IdOnly User, IdOnly Organization);

    private sealed record Page(IdOnly[] Items);
}

/// <param name="Method">HTTP method.</param>
/// <param name="Route">The route pattern as mapped, e.g. <c>/api/v1/members/{id}</c>.</param>
/// <param name="Path">The request path, filled with org B's IDs.</param>
/// <param name="Check">Assertion on A's response; null means "404".</param>
/// <param name="Body">The JSON body, valid apart from B's IDs, so only tenancy can refuse it.</param>
internal sealed record CrossTenantCase(
    string Method,
    string Route,
    Func<CrossTenantWorld, string> Path,
    Func<HttpResponseMessage, CrossTenantWorld, CancellationToken, Task>? Check = null,
    Func<CrossTenantWorld, object>? Body = null)
{
    public string Name => $"{Method} {Route}";
}

/// <summary>Two organizations, each with an owner and a pending device, and one open pairing code.</summary>
internal sealed record CrossTenantWorld(CrossTenantWorld.Tenant A, CrossTenantWorld.Tenant B, string PairingCode)
{
    internal sealed record Tenant(Guid OrganizationId, Guid UserId, Guid MembershipId, Guid DeviceId);
}
