using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Signora.Api.Devices;
using Signora.Api.Hosting;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// security.md TOK-6 over HTTP, end to end: a device paired and claimed through the APIs, then
/// revoked by an admin. Its next request is <c>401</c>, its next token attempt <c>403 device_revoked</c>
/// (database-schema.md §2.2, sync-protocol.md §3.4).
/// </summary>
public sealed class RevocationTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A token-authenticated device endpoint; the device API has none of its own yet.</summary>
    private static void MapProbe(WebApplication app) =>
        app.MapDeviceApi().RequireDeviceToken().MapGet("/probe", () => "ok");

    [Fact]
    public async Task A_revoked_device_is_401_on_its_next_request_and_403_on_its_next_token()
    {
        var admin = await postgres.TenantAsync(Role.Administrator);
        await using var app = await TestApi.StartAsync(MapProbe, connectionString: postgres.AppConnectionString, testAuth: true);
        using var client = app.GetTestClient();
        var device = new TestDevice();

        // Pair on the device host, claim on the app host.
        string code;
        using (var paired = await device.PairAsync(client))
        {
            Assert.Equal(HttpStatusCode.Created, paired.StatusCode);
            code = await TestDevice.CodeAsync(paired);
        }

        Guid deviceId;
        using (var claimed = await AdminAsync(app, client, admin, "/api/v1/devices/claim", new { code, name = "Entrance TV" }))
        {
            Assert.Equal(HttpStatusCode.Created, claimed.StatusCode);
            deviceId = (await claimed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }

        string token;
        using (var issued = await device.TokenAsync(client))
        {
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;
        }

        using (var before = await ProbeAsync(client, token))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        using (var revoked = await AdminAsync(app, client, admin, $"/api/v1/devices/{deviceId}/revoke"))
        {
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        }

        using var next = await ProbeAsync(client, token);
        Assert.Equal(HttpStatusCode.Unauthorized, next.StatusCode);
        Assert.Equal("token_invalid", await CodeOfAsync(next));

        using var nextToken = await device.TokenAsync(client);
        Assert.Equal(HttpStatusCode.Forbidden, nextToken.StatusCode);
        Assert.Equal("device_revoked", await CodeOfAsync(nextToken));

        // PAIR-8: the revoked key pairs again (pairing stays silent), but its new code cannot be claimed.
        using var repaired = await device.PairAsync(client);
        Assert.Equal(HttpStatusCode.Created, repaired.StatusCode);
        using var reclaimed = await AdminAsync(app, client, admin, "/api/v1/devices/claim", new { code = await TestDevice.CodeAsync(repaired), deviceId });
        Assert.Equal(HttpStatusCode.NotFound, reclaimed.StatusCode);
        Assert.Equal("pairing_code_invalid", await CodeOfAsync(reclaimed));
    }

    private static Task<HttpResponseMessage> AdminAsync(WebApplication app, HttpClient client, SeededTenant admin, string path, object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, TestApi.AppHost + path)
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        TestAuth.SignIn(request.Headers, admin.User.Id, admin.Organization.Id);
        request.Headers.Add(TestAuth.RoleHeader, "administrator");
        TestAuth.AddAntiforgery(request, app, admin.User.Id);
        return client.SendAsync(request, Ct);
    }

    private static Task<HttpResponseMessage> ProbeAsync(HttpClient client, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, TestApi.DeviceHost + "/device/v1/probe");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request, Ct);
    }

    private static async Task<string?> CodeOfAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString();
}
