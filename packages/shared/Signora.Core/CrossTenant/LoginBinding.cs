using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Organizations;

namespace Signora.Core.CrossTenant;

/// <summary>What the IdP said about the person signing in (claims of the validated ID token).</summary>
public sealed record OidcIdentity(string Issuer, string Subject, string? Email, bool EmailVerified, string? DisplayName);

/// <summary>Why a login was refused; recorded as <c>details.reason</c> of <c>auth.login_denied</c>.</summary>
public enum LoginDenial
{
    /// <summary>Neither the (issuer, subject) nor a verified email matches a user who may bind.</summary>
    UnknownUser,

    /// <summary>No bound user, and the IdP did not mark the email verified.</summary>
    EmailNotVerified,
    Disabled,
    NoMembership,
}

/// <summary>Either <see cref="User"/> and <see cref="Membership"/>, or <see cref="Denial"/>.</summary>
public sealed record LoginResult(AppUser? User, Membership? Membership, bool Bound, LoginDenial? Denial);

/// <summary>
/// Binds an OIDC login to a user (database-schema.md §2.1): by (issuer, subject); else an unbound
/// user with the same verified email is bound, or one a concurrent first login has just bound to
/// this same (issuer, subject) is logged in; otherwise the login is denied. Runs before the
/// request has a tenant, and finds the membership across organizations, hence CrossTenant. Only
/// an accepted login changes the user. A binding is left to the caller's save; a bound user's
/// last login is written at once. The caller runs both in one transaction with its audit entry.
/// </summary>
public sealed class LoginBinding(SignoraDbContext db, TimeProvider time)
{
    public async Task<LoginResult> BindAsync(OidcIdentity identity, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(
            u => u.OidcIssuer == identity.Issuer && u.OidcSubject == identity.Subject, ct);
        var bind = user is null;
        if (user is null)
        {
            if (string.IsNullOrWhiteSpace(identity.Email))
            {
                return Denied(LoginDenial.UnknownUser);
            }

            if (!identity.EmailVerified)
            {
                return Denied(LoginDenial.EmailNotVerified);
            }

            // A user bound to another subject never rebinds. One bound to this subject was bound by
            // a concurrent first login (another tab) that committed after the lookup above missed:
            // this is then an ordinary login of a bound user, not an unknown one.
            var email = identity.Email.Trim().ToLowerInvariant();
#pragma warning disable CA1862 // ToLower() translates to lower(email) = @p, which uses app_user_email_key.
            user = await db.Users.SingleOrDefaultAsync(
                u => u.Email.ToLower() == email
                    && (u.OidcIssuer == null || (u.OidcIssuer == identity.Issuer && u.OidcSubject == identity.Subject)),
                ct);
#pragma warning restore CA1862
            if (user is null)
            {
                return Denied(LoginDenial.UnknownUser);
            }

            bind = user.OidcIssuer is null;
        }

        if (user.DisabledAt is not null)
        {
            return Denied(LoginDenial.Disabled);
        }

        // The MVP runs one organization; with several, the oldest membership wins until there is a switcher.
        var membership = await db.Memberships.IgnoreQueryFilters([SignoraDbContext.TenantFilter])
            .Where(m => m.UserId == user.Id)
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .FirstOrDefaultAsync(ct);
        if (membership is null)
        {
            return Denied(LoginDenial.NoMembership);
        }

        var now = time.GetUtcNow();
        var displayName = string.IsNullOrWhiteSpace(identity.DisplayName) ? null : identity.DisplayName;
        if (bind)
        {
            // Bound only now: a denied login (disabled, no membership) must not claim the user.
            // Saved with the caller's audit entry; the row version stops a concurrent binding.
            user.OidcIssuer = identity.Issuer;
            user.OidcSubject = identity.Subject;
            user.LastLoginAt = now;
            user.DisplayName = displayName ?? user.DisplayName;
        }
        else
        {
            // Bookkeeping only, so without the row version check: concurrent logins of one
            // user (two tabs, phone and laptop) must not fail each other.
            await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(
                s => s.SetProperty(u => u.LastLoginAt, now).SetProperty(u => u.DisplayName, u => displayName ?? u.DisplayName),
                ct);
        }

        return new LoginResult(user, membership, bind, null);
    }

    private static LoginResult Denied(LoginDenial denial) => new(null, null, false, denial);
}
