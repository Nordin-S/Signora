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
        // B's asset answers like one that does not exist (database-schema.md §3, step 6).
        new("PATCH", "/api/v1/organization", _ => "/api/v1/organization", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Problem>(ct);
            Assert.Equal(["fallbackAssetId"], body?.Errors.Keys);
        }, w => new { fallbackAssetId = w.B.MediaAssetId }),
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
        // B's device among A's: unknown, so the whole request is refused and nothing changes.
        new("POST", "/api/v1/devices/bulk-update", _ => "/api/v1/devices/bulk-update", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Problem>(ct);
            Assert.Equal(["deviceIds"], body?.Errors.Keys);
        }, w => new { deviceIds = new[] { w.A.DeviceId, w.B.DeviceId }, changes = new { location = "Taken" } }),
        // B's pending device with a valid open code: the device is not found, the code stays open.
        new("POST", "/api/v1/devices/claim", _ => "/api/v1/devices/claim", Body: w => new { code = w.PairingCode, deviceId = w.B.DeviceId }),
        new("POST", "/api/v1/devices/{id:guid}/revoke", w => $"/api/v1/devices/{w.B.DeviceId}/revoke"),
        // B's device takes no command from A, and its commands and log bundles are not listed or downloaded.
        new("POST", "/api/v1/devices/{id:guid}/commands", w => $"/api/v1/devices/{w.B.DeviceId}/commands", Body: _ => new { type = "reboot" }),
        new("GET", "/api/v1/devices/{id:guid}/commands", w => $"/api/v1/devices/{w.B.DeviceId}/commands"),
        new("GET", "/api/v1/devices/{id:guid}/log-uploads", w => $"/api/v1/devices/{w.B.DeviceId}/log-uploads"),
        new("GET", "/api/v1/devices/{id:guid}/log-uploads/{logId:guid}/download", w => $"/api/v1/devices/{w.B.DeviceId}/log-uploads/{w.B.LogUploadId}/download"),
        new("GET", "/api/v1/advertisements", _ => "/api/v1/advertisements", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Page>(ct);
            Assert.Equal([world.A.AdvertisementId], body?.Items.Select(i => i.Id));
        }),
        // B's asset answers like one that does not exist (database-schema.md §3, step 6).
        new("POST", "/api/v1/advertisements", _ => "/api/v1/advertisements", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Problem>(ct);
            Assert.Equal(["mediaAssetId"], body?.Errors.Keys);
        }, w => new { name = "Taken", mediaAssetId = w.B.MediaAssetId, durationSeconds = 10, fit = (string?)null, backgroundColor = (string?)null, enabled = true }),
        new("GET", "/api/v1/advertisements/{id:guid}", w => $"/api/v1/advertisements/{w.B.AdvertisementId}"),
        new("PATCH", "/api/v1/advertisements/{id:guid}", w => $"/api/v1/advertisements/{w.B.AdvertisementId}", Body: _ => new { name = "Taken" }),
        new("DELETE", "/api/v1/advertisements/{id:guid}", w => $"/api/v1/advertisements/{w.B.AdvertisementId}"),
        new("GET", "/api/v1/playlists", _ => "/api/v1/playlists", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Page>(ct);
            Assert.Equal([world.A.PlaylistId], body?.Items.Select(i => i.Id));
        }),
        // B's advertisement answers like one that does not exist (database-schema.md §3, step 6).
        new("POST", "/api/v1/playlists", _ => "/api/v1/playlists", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Problem>(ct);
            Assert.Equal(["items[0].advertisementId"], body?.Errors.Keys);
        }, w => new { name = "Taken", items = new[] { new { advertisementId = w.B.AdvertisementId } } }),
        new("GET", "/api/v1/playlists/{id:guid}", w => $"/api/v1/playlists/{w.B.PlaylistId}"),
        new("PUT", "/api/v1/playlists/{id:guid}", w => $"/api/v1/playlists/{w.B.PlaylistId}", Body: _ => new { name = "Taken", items = Array.Empty<object>() }),
        new("DELETE", "/api/v1/playlists/{id:guid}", w => $"/api/v1/playlists/{w.B.PlaylistId}"),
        new("GET", "/api/v1/campaigns", _ => "/api/v1/campaigns", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Page>(ct);
            Assert.Equal([world.A.CampaignId], body?.Items.Select(i => i.Id));
        }),
        // B's playlist and B's device answer like ones that do not exist (database-schema.md §3, step 6).
        new("POST", "/api/v1/campaigns", _ => "/api/v1/campaigns", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Problem>(ct);
            Assert.Equal(["deviceIds", "playlistId"], body?.Errors.Keys.Order());
        }, w => new { name = "Taken", playlistId = w.B.PlaylistId, deviceIds = new[] { w.B.DeviceId } }),
        new("GET", "/api/v1/campaigns/{id:guid}", w => $"/api/v1/campaigns/{w.B.CampaignId}"),
        new("PATCH", "/api/v1/campaigns/{id:guid}", w => $"/api/v1/campaigns/{w.B.CampaignId}", Body: _ => new { name = "Taken" }),
        new("DELETE", "/api/v1/campaigns/{id:guid}", w => $"/api/v1/campaigns/{w.B.CampaignId}"),
        // B's campaign, with B's device in the body: nothing is deployed (the device is not touched either).
        new("POST", "/api/v1/campaigns/{id:guid}/deploy-preview", w => $"/api/v1/campaigns/{w.B.CampaignId}/deploy-preview", Body: w => new { deviceIds = new[] { w.B.DeviceId } }),
        new("POST", "/api/v1/campaigns/{id:guid}/deploy", w => $"/api/v1/campaigns/{w.B.CampaignId}/deploy", Body: w => new { deviceIds = new[] { w.B.DeviceId } }),
        new("GET", "/api/v1/deployments", _ => "/api/v1/deployments", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Page>(ct);
            Assert.Equal([world.A.DeploymentId], body?.Items.Select(i => i.Id));
        }),
        new("GET", "/api/v1/deployments/{id:guid}", w => $"/api/v1/deployments/{w.B.DeploymentId}"),
        // B's deployment, with B's device in the body: nothing is assigned.
        new("POST", "/api/v1/deployments/{id:guid}/redeploy", w => $"/api/v1/deployments/{w.B.DeploymentId}/redeploy", Body: w => new { deviceIds = new[] { w.B.DeviceId } }),
        // Counts and lists show A alone: A's pending device, asset and deployment, never B's.
        new("GET", "/api/v1/dashboard", _ => "/api/v1/dashboard", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<DashboardBody>(ct);
            Assert.Equal((1, 1), (body?.Devices.Total, body?.MediaAssets));
            Assert.Equal([world.A.DeploymentId], body?.RecentDeployments.Select(d => d.Id));
        }),
        new("POST", "/api/v1/media/uploads", _ => "/api/v1/media/uploads", async (response, world, ct) =>
        {
            // There is no organization to pass: the asset lands in A, and so does its storage key.
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<StartedUpload>(ct);
            Assert.NotEqual(world.B.MediaAssetId, body?.Asset.Id);
            Assert.Contains($"/originals/{world.A.OrganizationId}/", body?.Upload.Url.AbsolutePath, StringComparison.Ordinal);
        }, _ => new { filename = "a.jpg", mimeType = "image/jpeg", sizeBytes = 10 }),
        new("POST", "/api/v1/media/{id:guid}/complete", w => $"/api/v1/media/{w.B.MediaAssetId}/complete"),
        new("GET", "/api/v1/media", _ => "/api/v1/media", async (response, world, ct) =>
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<Page>(ct);
            Assert.Equal([world.A.MediaAssetId], body?.Items.Select(i => i.Id));
        }),
        new("GET", "/api/v1/media/{id:guid}", w => $"/api/v1/media/{w.B.MediaAssetId}"),
        new("PATCH", "/api/v1/media/{id:guid}", w => $"/api/v1/media/{w.B.MediaAssetId}", Body: _ => new { name = "Taken" }),
        new("DELETE", "/api/v1/media/{id:guid}", w => $"/api/v1/media/{w.B.MediaAssetId}"),
        new("POST", "/api/v1/media/{id:guid}/reprocess", w => $"/api/v1/media/{w.B.MediaAssetId}/reprocess"),
        new("GET", "/api/v1/media/{id:guid}/thumbnail", w => $"/api/v1/media/{w.B.MediaAssetId}/thumbnail"),
        new("GET", "/api/v1/media/{id:guid}/preview", w => $"/api/v1/media/{w.B.MediaAssetId}/preview"),
        // Platform endpoints (player releases): no tenant IDs, no tenant data. A member of an
        // organization is not a platform admin, so each answers 403 whatever the role (api-spec.md §3).
        new("GET", "/api/v1/system/player-releases", _ => "/api/v1/system/player-releases", Forbidden),
        new("POST", "/api/v1/system/player-releases", _ => "/api/v1/system/player-releases", Forbidden, _ => new
        {
            version = "9.9.9",
            sha256 = new string('a', 64),
            sizeBytes = 1,
            signature = Convert.ToBase64String(new byte[64]),
            signingKeyId = "release-test",
        }),
        new("POST", "/api/v1/system/player-releases/{id:guid}/publish", _ => $"/api/v1/system/player-releases/{Guid.CreateVersion7()}/publish", Forbidden),
        new("DELETE", "/api/v1/system/player-releases/{id:guid}", _ => $"/api/v1/system/player-releases/{Guid.CreateVersion7()}", Forbidden),
    ];

    private static Task Forbidden(HttpResponseMessage response, CrossTenantWorld world, CancellationToken ct)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        return Task.CompletedTask;
    }

    public static CrossTenantCase Find(string name) => All.Single(c => c.Name == name);

    private sealed record IdOnly(Guid Id);

    private sealed record Me(IdOnly User, IdOnly Organization);

    private sealed record Page(IdOnly[] Items);

    private sealed record DashboardDevicesBody(int Total);

    private sealed record DashboardBody(DashboardDevicesBody Devices, int MediaAssets, IdOnly[] RecentDeployments);

    private sealed record Problem(Dictionary<string, string[]> Errors);

    private sealed record UploadTarget(Uri Url);

    private sealed record StartedUpload(IdOnly Asset, UploadTarget Upload);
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

/// <summary>
/// Two organizations, each with an owner, a pending device, an image advertisement with its
/// asset (ready, with a thumbnail and a rendition) and a playlist holding it, and one open pairing code.
/// </summary>
internal sealed record CrossTenantWorld(CrossTenantWorld.Tenant A, CrossTenantWorld.Tenant B, string PairingCode)
{
    internal sealed record Tenant(
        Guid OrganizationId,
        Guid UserId,
        Guid MembershipId,
        Guid DeviceId,
        Guid MediaAssetId,
        Guid AdvertisementId,
        Guid PlaylistId,
        Guid CampaignId,
        Guid DeploymentId,
        Guid LogUploadId);
}
