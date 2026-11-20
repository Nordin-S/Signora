using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Devices;

namespace Signora.Core.CrossTenant;

/// <summary>A valid access token's device, from <see cref="DeviceAuthLookup.FindTokenAsync"/>.</summary>
public sealed record DeviceTokenAccess(Guid DeviceId, Guid OrganizationId, DateTimeOffset ExpiresAt);

/// <summary>
/// The device API's lookups that run before the request has a tenant (database-schema.md §3): the
/// key behind a pairing or token request, and the device behind an access token. Their results
/// give the request its tenant.
/// </summary>
public sealed class DeviceAuthLookup(SignoraDbContext db)
{
    /// <summary>
    /// The credential bound to <paramref name="keyFingerprint"/>, active or revoked, tracked so the
    /// caller can update it once it has set the tenant. A key is bound at most once, platform-wide.
    /// </summary>
    public Task<DeviceCredential?> FindCredentialAsync(string keyFingerprint, CancellationToken ct) =>
        db.DeviceCredentials.IgnoreQueryFilters([SignoraDbContext.TenantFilter])
            .SingleOrDefaultAsync(c => c.KeyFingerprint == keyFingerprint, ct);

    /// <summary>
    /// The device and tenant of an access token, found by its hash and joined to an active
    /// credential, so a revoked credential's tokens stop at once (sync-protocol.md §3.3, D4). An
    /// expired token is returned too: the caller tells <c>token_expired</c> from <c>token_invalid</c>.
    /// </summary>
    public Task<DeviceTokenAccess?> FindTokenAsync(byte[] tokenHash, CancellationToken ct) =>
        db.DeviceAccessTokens.IgnoreQueryFilters([SignoraDbContext.TenantFilter])
            .Where(t => t.TokenHash == tokenHash)
            .Join(
                db.DeviceCredentials.IgnoreQueryFilters([SignoraDbContext.TenantFilter]).Where(c => c.Status == CredentialStatus.Active),
                t => t.CredentialId,
                c => c.Id,
                (t, _) => new DeviceTokenAccess(t.DeviceId, t.OrganizationId, t.ExpiresAt))
            .SingleOrDefaultAsync(ct);
}
