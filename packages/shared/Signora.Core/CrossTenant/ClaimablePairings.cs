using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Devices;

namespace Signora.Core.CrossTenant;

/// <summary>
/// Finds the pairing a claim may bind (api-spec.md §4.2). Cross-tenant because a key is bound at
/// most once across all organizations: a key with a credential anywhere, active or revoked, is
/// never claimed again (security.md PAIR-8).
/// </summary>
public sealed class ClaimablePairings(SignoraDbContext db)
{
    /// <summary>
    /// The open pairing (unclaimed, unexpired) with <paramref name="code"/> whose key has no
    /// credential; null otherwise. The caller answers every null the same way, so unknown, expired,
    /// claimed and revoked-key codes are indistinguishable (security.md PAIR-1, PAIR-8).
    /// </summary>
    public Task<DevicePairing?> FindAsync(string code, DateTimeOffset now, CancellationToken ct)
    {
        now = now.ToUniversalTime();
        var credentials = db.DeviceCredentials.IgnoreQueryFilters([SignoraDbContext.TenantFilter]);
        return db.DevicePairings
            .Where(p => p.Code == code && p.ClaimedAt == null && p.ExpiresAt > now)
            .Where(p => !credentials.Any(c => c.KeyFingerprint == p.KeyFingerprint))
            .SingleOrDefaultAsync(ct);
    }
}
