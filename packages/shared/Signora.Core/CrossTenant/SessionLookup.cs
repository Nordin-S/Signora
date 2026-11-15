using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Organizations;

namespace Signora.Core.CrossTenant;

/// <summary>What a session may do right now: the membership's role and the user's platform flag.</summary>
public sealed record SessionAccess(Role Role, bool IsPlatformAdmin);

/// <summary>
/// Re-reads a session's role on each request (api-spec.md §3), before the request has a tenant:
/// the tenant is set from the session only once this confirms it.
/// </summary>
public sealed class SessionLookup(SignoraDbContext db)
{
    /// <summary>Null when the user is gone or disabled, or no longer a member of the organization.</summary>
    public Task<SessionAccess?> FindAsync(Guid userId, Guid organizationId, CancellationToken ct) =>
        db.Memberships.IgnoreQueryFilters([SignoraDbContext.TenantFilter])
            .Where(m => m.UserId == userId && m.OrganizationId == organizationId)
            .Join(db.Users.Where(u => u.DisabledAt == null), m => m.UserId, u => u.Id, (m, u) => new SessionAccess(m.Role, u.IsPlatformAdmin))
            .SingleOrDefaultAsync(ct);
}
