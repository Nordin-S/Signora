using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Devices;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary><c>POST /device/v1/pairing</c> (api-spec.md §8.1; security.md PAIR-9, TOK-3).</summary>
public sealed class PairingTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<WebApplication> StartAsync() => TestApi.StartAsync(connectionString: postgres.AppConnectionString, behindProxy: true);

    [Fact]
    public async Task A_new_key_gets_a_code_and_the_pairing_is_stored()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.7");
        var device = new TestDevice();

        using var response = await device.PairAsync(client, new
        {
            model = "Raspberry Pi 4 Model B Rev 1.5",
            serial = "10000000abcdef01",
            macs = new List<string> { "dc:a6:32:01:02:03" },
            playerVersion = "1.0.0",
            hostname = "signora-3f9a1c",
            edid = "dropped",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var code = body.GetProperty("code").GetString()!;
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{8}$", code);
        Assert.Equal($"{code[..4]}-{code[4..]}", body.GetProperty("displayCode").GetString());
        Assert.Equal($"{TestApi.PublicAppUrl}/devices/claim#code={code}", body.GetProperty("claimUrl").GetString());
        Assert.Equal(5, body.GetProperty("pollIntervalSeconds").GetInt32());

        await using var db = postgres.CreateContext();
        var pairing = await db.DevicePairings.SingleAsync(p => p.Id == body.GetProperty("pairingId").GetGuid(), Ct);
        Assert.Equal(device.Fingerprint, pairing.KeyFingerprint);
        Assert.Equal(device.PublicKey, pairing.PublicKey);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), pairing.RequesterIp);
        Assert.Equal(body.GetProperty("expiresAt").GetDateTimeOffset(), pairing.ExpiresAt, TimeSpan.FromMilliseconds(1));
        Assert.InRange(pairing.ExpiresAt - pairing.CreatedAt, TimeSpan.FromMinutes(14.9), TimeSpan.FromMinutes(15.1));
        var info = JsonDocument.Parse(pairing.DeviceInfo).RootElement;
        Assert.Equal("signora-3f9a1c", info.GetProperty("hostname").GetString());
        Assert.False(info.TryGetProperty("edid", out _));
    }

    [Fact]
    public async Task Emoji_and_other_scripts_are_plain_text()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await new TestDevice().PairAsync(client, new { hostname = "skärm-📺-東京" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Device_info_is_optional()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await new TestDevice().PairAsync(client);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    /// <summary>TOK-3: the all-zero key, low-order points and non-canonical encodings.</summary>
    [Theory]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")] // y = 0, order 4
    [InlineData("0100000000000000000000000000000000000000000000000000000000000000")] // the identity
    [InlineData("ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f")] // y = -1, order 2
    [InlineData("c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a")] // order 8
    [InlineData("26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc05")] // order 8
    [InlineData("edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f")] // y = p: not canonical
    [InlineData("eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f")] // y = p + 1: not canonical
    [InlineData("0102")] // too short
    public async Task Invalid_and_low_order_public_keys_are_rejected(string hex)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(
            TestApi.DeviceHost + "/device/v1/pairing",
            new { publicKey = System.Buffers.Text.Base64Url.EncodeToString(Convert.FromHexString(hex)) },
            Ct);

        await AssertValidationErrorAsync(response, "publicKey");
    }

    [Theory]
    [InlineData("not base64url!")]
    [InlineData("")]
    public async Task A_public_key_that_is_not_base64url_is_rejected(string publicKey)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.PostAsJsonAsync(TestApi.DeviceHost + "/device/v1/pairing", new { publicKey }, Ct);

        await AssertValidationErrorAsync(response, "publicKey");
    }

    public static TheoryData<string, object> OversizedDeviceInfo => new()
    {
        { "deviceInfo.model", new { model = new string('m', 101) } },
        { "deviceInfo.serial", new { serial = new string('s', 65) } },
        { "deviceInfo.hostname", new { hostname = "evil\u001b[2Jhost" } },
        { "deviceInfo.playerVersion", new { playerVersion = "1.0\n<script>" } },
        { "deviceInfo.model", new { model = "Pi ‮gnp.exe" } }, // right-to-left override
        { "deviceInfo.hostname", new { hostname = "sig​nora" } }, // zero-width space
        { "deviceInfo.serial", new { serial = "abc﻿" } }, // zero-width no-break space
        { "deviceInfo.macs", new { macs = Enumerable.Repeat("dc:a6:32:01:02:03", 9).ToArray() } },
        { "deviceInfo.macs", new { macs = new List<string> { "DC-A6-32-01-02-03" } } },
        { "deviceInfo.macs", new { macs = new List<string> { "dc:a6:32:01:02:03\n" } } },
    };

    /// <summary>PAIR-9: bounded fields, no control characters.</summary>
    [Theory]
    [MemberData(nameof(OversizedDeviceInfo))]
    public async Task Device_info_beyond_the_limits_is_rejected(string field, object deviceInfo)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await new TestDevice().PairAsync(client, deviceInfo);

        await AssertValidationErrorAsync(response, field);
    }

    /// <summary>PAIR-9: a lone surrogate, sent as a JSON escape (serializers on the client side replace it).</summary>
    [Theory]
    [InlineData(@"lone \ud800 high")]
    [InlineData(@"lone \udc00 low")]
    [InlineData(@"\udc00\ud800 reversed")]
    public async Task Lone_surrogates_are_rejected(string escapedModel)
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var json = "{\"publicKey\":\"" + new TestDevice().PublicKeyText + "\",\"deviceInfo\":{\"model\":\"" + escapedModel + "\"}}";

        using var response = await client.PostAsync(
            TestApi.DeviceHost + "/device/v1/pairing", new StringContent(json, System.Text.Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await ProblemCodeAsync(response));
    }

    [Fact]
    public async Task A_key_with_an_active_credential_is_told_to_get_a_token()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await device.PairAsync(client);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("device_has_credential", await ProblemCodeAsync(response));
    }

    /// <summary>PAIR-8: /pairing is unauthenticated, so it does not reveal that a key is revoked.</summary>
    [Fact]
    public async Task A_revoked_key_is_paired_as_usual()
    {
        var tenant = await postgres.TenantAsync();
        var device = new TestDevice();
        await device.ClaimAsync(postgres, tenant.Organization.Id, CredentialStatus.Revoked);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        using var response = await device.PairAsync(client);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    internal static async Task<string?> ProblemCodeAsync(HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return problem.GetProperty("code").GetString();
    }

    private static async Task AssertValidationErrorAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("validation_failed", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"No error for {field}: {problem}");
    }
}
