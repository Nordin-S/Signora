using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Signora.Core.Devices;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>A player's side of pairing and the token exchange: an Ed25519 key and the device API calls.</summary>
internal sealed class TestDevice
{
    private readonly byte[] _privateKey = RandomNumberGenerator.GetBytes(32);

    public TestDevice()
    {
        PublicKey = new byte[32];
        Ed25519.GeneratePublicKey(_privateKey, 0, PublicKey, 0);
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(PublicKey));
    }

    public byte[] PublicKey { get; }

    public string PublicKeyText => Base64Url.EncodeToString(PublicKey);

    public string Fingerprint { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static byte[] Message(Guid challengeId, string nonce, string fingerprint) =>
        Encoding.UTF8.GetBytes($"signora-device-token-v1\n{challengeId}\n{nonce}\n{fingerprint}");

    public byte[] SignBytes(byte[] message)
    {
        var signature = new byte[64];
        Ed25519.Sign(_privateKey, 0, message, 0, message.Length, signature, 0);
        return signature;
    }

    public string Sign(Guid challengeId, string nonce) => Base64Url.EncodeToString(SignBytes(Message(challengeId, nonce, Fingerprint)));

    public Task<HttpResponseMessage> PairAsync(HttpClient client, object? deviceInfo = null) =>
        client.PostAsJsonAsync(TestApi.DeviceHost + "/device/v1/pairing", new { publicKey = PublicKeyText, deviceInfo }, Ct);

    public static async Task<(Guid Id, string Nonce)> ChallengeAsync(HttpClient client)
    {
        using var response = await client.PostAsync(TestApi.DeviceHost + "/device/v1/token/challenge", null, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (body.GetProperty("challengeId").GetGuid(), body.GetProperty("nonce").GetString()!);
    }

    /// <summary>A fresh challenge, signed with this key unless <paramref name="sign"/> says otherwise.</summary>
    public async Task<HttpResponseMessage> TokenAsync(HttpClient client, Func<Guid, string, string>? sign = null)
    {
        var (id, nonce) = await ChallengeAsync(client);
        return await TokenAsync(client, id, (sign ?? Sign)(id, nonce));
    }

    public Task<HttpResponseMessage> TokenAsync(HttpClient client, Guid challengeId, string signature) =>
        client.PostAsJsonAsync(
            TestApi.DeviceHost + "/device/v1/token",
            new { challengeId, keyFingerprint = Fingerprint, signature },
            Ct);

    /// <summary>Binds this key to a new device of <paramref name="organizationId"/>, as a claim does.</summary>
    public async Task<(Device Device, DeviceCredential Credential)> ClaimAsync(
        PostgresFixture postgres,
        Guid organizationId,
        CredentialStatus status = CredentialStatus.Active)
    {
        var device = new Device { Name = "Screen " + Guid.CreateVersion7().ToString("N")[^8..], ActivatedAt = DateTimeOffset.UtcNow };
        var credential = new DeviceCredential
        {
            DeviceId = device.Id,
            PublicKey = PublicKey,
            KeyFingerprint = Fingerprint,
            Status = status,
            RevokedAt = status == CredentialStatus.Revoked ? DateTimeOffset.UtcNow : null,
        };
        await using var db = postgres.CreateContext(organizationId);
        db.AddRange(device, credential);
        await db.SaveChangesAsync(Ct);
        return (device, credential);
    }

    public static async Task<string> CodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("code").GetString()!;
    }
}
