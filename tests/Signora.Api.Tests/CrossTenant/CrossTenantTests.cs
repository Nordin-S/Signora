using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Signora.Core.Advertisements;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Playlists;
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
        if (endpoint.Body is { } body)
        {
            request.Content = JsonContent.Create(body(world));
        }

        if (endpoint.Method != "GET")
        {
            TestAuth.AddAntiforgery(request, app, world.A.UserId);
        }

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

    private async Task<CrossTenantWorld> SeedAsync() =>
        new(await SeedTenantAsync(), await SeedTenantAsync(), (await postgres.PairingAsync()).Code);

    private async Task<CrossTenantWorld.Tenant> SeedTenantAsync()
    {
        var seeded = await postgres.TenantAsync(Role.Owner);
        var device = new Device { Name = "Pending" };
        var (asset, _) = await postgres.ImageAssetAsync(seeded.Organization.Id);
        var advertisement = new Advertisement { Name = "Poster", MediaAssetId = asset.Id, DurationSeconds = 10 };
        var playlist = new Playlist { Name = "Lobby" };
        await using (var db = postgres.CreateContext(seeded.Organization.Id))
        {
            db.AddRange(device, advertisement, playlist);
            db.PlaylistItems.Add(new PlaylistItem { PlaylistId = playlist.Id, AdvertisementId = advertisement.Id, Position = 0 });
            // So that thumbnail and preview would redirect, were the asset A's.
            (await db.MediaAssets.SingleAsync(a => a.Id == asset.Id, TestContext.Current.CancellationToken)).ThumbnailKey =
                $"thumbnails/{seeded.Organization.Id}/{asset.Id}.webp";
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var campaign = new Signora.Core.Deployments.Campaign { Name = "Campaign", PlaylistId = playlist.Id };
        await using (var db = postgres.CreateContext(seeded.Organization.Id))
        {
            db.Campaigns.Add(campaign);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var upload = new DeviceLogUpload { DeviceId = device.Id, StorageKey = $"logs/{seeded.Organization.Id}/{device.Id}/{Guid.CreateVersion7()}.jsonl.gz", SizeBytes = 10 };
        await using (var db = postgres.CreateContext(seeded.Organization.Id))
        {
            db.DeviceLogUploads.Add(upload);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var deployment = new Signora.Core.Deployments.Deployment
        {
            CampaignId = campaign.Id,
            Version = 1,
            PlaylistId = playlist.Id,
            Snapshot = "{}",
            TargetDeviceIds = [device.Id],
        };
        await using (var db = postgres.CreateContext(seeded.Organization.Id))
        {
            db.Deployments.Add(deployment);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return new CrossTenantWorld.Tenant(
            seeded.Organization.Id, seeded.User.Id, seeded.Membership.Id, device.Id, asset.Id, advertisement.Id, playlist.Id, campaign.Id, deployment.Id, upload.Id);
    }
}
