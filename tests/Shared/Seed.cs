using System.Security.Cryptography;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;

namespace Signora.Testing;

/// <summary>An organization with one member.</summary>
public sealed record SeededTenant(Organization Organization, AppUser User, Membership Membership);

/// <summary>Rows most database tests start from, each with unique names so tests can share a database.</summary>
public static class Seed
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An unbound user (no OIDC identity yet), as an Owner pre-creates one.</summary>
    public static async Task<AppUser> UserAsync(this PostgresFixture postgres, string? email = null)
    {
        var user = new AppUser { Email = email ?? UniqueEmail() };
        await using var db = postgres.CreateContext();
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user;
    }

    /// <summary>A new organization whose only member, a new user, has <paramref name="role"/>.</summary>
    public static async Task<SeededTenant> TenantAsync(this PostgresFixture postgres, Role role = Role.Owner, string? email = null)
    {
        var organization = new Organization { Name = "Tenant " + Guid.CreateVersion7().ToString()[..8] };
        var user = new AppUser { Email = email ?? UniqueEmail() };
        await using (var db = postgres.CreateContext())
        {
            db.AddRange(organization, user);
            await db.SaveChangesAsync(Ct);
        }

        var membership = new Membership { UserId = user.Id, Role = role };
        await using (var db = postgres.CreateContext(organization.Id))
        {
            db.Memberships.Add(membership);
            await db.SaveChangesAsync(Ct);
        }

        return new SeededTenant(organization, user, membership);
    }

    /// <summary>A device of <paramref name="organizationId"/> as a claim leaves it: activated, with an active credential.</summary>
    public static async Task<(Device Device, DeviceCredential Credential)> PairedDeviceAsync(this PostgresFixture postgres, Guid organizationId)
    {
        var (device, credential) = PairedDevice();
        await using var db = postgres.CreateContext(organizationId);
        db.AddRange(device, credential);
        await db.SaveChangesAsync(Ct);
        return (device, credential);
    }

    /// <summary>The unsaved rows of <see cref="PairedDeviceAsync"/>, for a test with its own database.</summary>
    public static (Device Device, DeviceCredential Credential) PairedDevice()
    {
        // The random tail: a UUIDv7 starts with its timestamp.
        var device = new Device { Name = "Screen " + Guid.CreateVersion7().ToString("N")[^8..], ActivatedAt = DateTimeOffset.UtcNow };
        var (publicKey, fingerprint) = DeviceKey();
        var credential = new DeviceCredential
        {
            DeviceId = device.Id,
            PublicKey = publicKey,
            KeyFingerprint = fingerprint,
            Status = CredentialStatus.Active,
        };
        return (device, credential);
    }

    /// <summary>32 random bytes and their fingerprint. The schema checks only the length, not the curve.</summary>
    public static (byte[] PublicKey, string Fingerprint) DeviceKey()
    {
        var publicKey = RandomNumberGenerator.GetBytes(32);
        return (publicKey, Convert.ToHexStringLower(SHA256.HashData(publicKey)));
    }

    public static string UniqueEmail() => $"{Guid.CreateVersion7()}@example.com";

    /// <summary>
    /// An open pairing, as <c>POST /device/v1/pairing</c> leaves it: a random code, and a new key
    /// unless <paramref name="publicKey"/> reuses one.
    /// </summary>
    public static async Task<DevicePairing> PairingAsync(this PostgresFixture postgres, byte[]? publicKey = null, TimeSpan? expiresIn = null)
    {
        publicKey ??= DeviceKey().PublicKey;
        var pairing = new DevicePairing
        {
            Code = PairingCode(),
            PublicKey = publicKey,
            KeyFingerprint = Convert.ToHexStringLower(SHA256.HashData(publicKey)),
            ExpiresAt = DateTimeOffset.UtcNow + (expiresIn ?? TimeSpan.FromMinutes(15)),
        };
        await using var db = postgres.CreateContext();
        db.DevicePairings.Add(pairing);
        await db.SaveChangesAsync(Ct);
        return pairing;
    }

    /// <summary>8 random symbols of Crockford base32 (40 bits, so unique enough among open pairings).</summary>
    public static string PairingCode()
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        return new string(RandomNumberGenerator.GetItems<char>(alphabet, 8));
    }

    /// <summary>A processed image asset of <paramref name="organizationId"/> with its <c>image_1080p</c> rendition.</summary>
    public static async Task<(MediaAsset Asset, MediaRendition Rendition)> ImageAssetAsync(this PostgresFixture postgres, Guid organizationId)
    {
        var asset = new MediaAsset
        {
            Kind = MediaKind.Image,
            Name = "poster.jpg",
            OriginalFilename = "poster.jpg",
            MimeType = "image/jpeg",
            SizeBytes = 123_456,
            StorageKey = $"originals/{organizationId}/{Guid.CreateVersion7()}",
            ChecksumSha256 = Checksum(),
            Width = 1920,
            Height = 1080,
            Status = MediaAssetStatus.Ready,
        };
        var checksum = Checksum();
        var rendition = new MediaRendition
        {
            MediaAssetId = asset.Id,
            Profile = RenditionProfile.Image_1080p,
            StorageKey = $"renditions/{organizationId}/{checksum}.jpg",
            ChecksumSha256 = checksum,
            SizeBytes = 98_765,
            MimeType = "image/jpeg",
            Width = 1920,
            Height = 1080,
        };
        await using var db = postgres.CreateContext(organizationId);
        db.AddRange(asset, rendition);
        await db.SaveChangesAsync(Ct);
        return (asset, rendition);
    }

    /// <summary>A random SHA-256 as lowercase hex, the format checksum columns require.</summary>
    public static string Checksum() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
