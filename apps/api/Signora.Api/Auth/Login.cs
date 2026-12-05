using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Audit;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Tenancy;

namespace Signora.Api.Auth;

/// <summary>
/// The OIDC callback after the ID token is validated: bind the user (database-schema.md §2.1),
/// replace the IdP's claims with the session's, and audit the outcome.
/// </summary>
internal static class Login
{
    /// <summary>The SPA page for a person the IdP knows but Signora does not let in.</summary>
    public const string NoAccessPath = "/no-access";

    /// <summary>
    /// <c>/no-access</c>, carrying where the person was headed so "Sign in" can return there (#178). The
    /// value is re-validated here (it came back through the protected state, but this is a redirect
    /// target); <c>/</c> is the default and is left out. Never the pairing code: it is in the fragment (PAIR-10).
    /// </summary>
    internal static string NoAccessUrl(string? returnUrl)
    {
        var local = AuthEndpoints.LocalReturnUrl(returnUrl);
        return local == "/" ? NoAccessPath : NoAccessPath + "?returnUrl=" + Uri.EscapeDataString(local);
    }

    public static async Task OnTokenValidatedAsync(TokenValidatedContext context)
    {
        var claims = context.Principal!;
        var identity = new OidcIdentity(
            Issuer: claims.FindFirst("iss")?.Value ?? throw new InvalidOperationException("The ID token has no issuer."),
            Subject: claims.FindFirst("sub")?.Value ?? throw new InvalidOperationException("The ID token has no subject."),
            Email: claims.FindFirst("email")?.Value,
            EmailVerified: bool.TryParse(claims.FindFirst("email_verified")?.Value, out var verified) && verified,
            DisplayName: claims.FindFirst("name")?.Value);

        var services = context.HttpContext.RequestServices;
        var ct = context.HttpContext.RequestAborted;
        var db = services.GetRequiredService<SignoraDbContext>();
        var audit = services.GetRequiredService<AuditTrail>();
        var binding = services.GetRequiredService<LoginBinding>();

        // The login's writes (binding or last_login_at) commit with its audit entry, or not at all.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        for (var attempt = 1; ; attempt++)
        {
            var result = await binding.BindAsync(identity, ct);
            if (result is not { User: { } user, Membership: { } membership })
            {
                await DenyAsync(context, db, audit, identity, result.Denial, ct);
                await transaction.CommitAsync(ct);
                return;
            }

            // The entry belongs to the organization signed in to, and its actor is the user.
            services.GetRequiredService<TenantContext>().Set(membership.OrganizationId, user.IsPlatformAdmin);
            context.Principal = Session.CreatePrincipal(user.Id, membership.OrganizationId);
            context.HttpContext.User = context.Principal;
            audit.Record("auth.login", "app_user", user.Id, result.Bound
                ? new Dictionary<string, object?> { ["bound"] = true, ["issuer"] = identity.Issuer }
                : null);
            try
            {
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (result.Bound && attempt == 1)
            {
                // A concurrent first login (another tab or device) bound this user first. EF rolled
                // back to its savepoint; the next attempt finds the user by subject.
                db.ChangeTracker.Clear();
            }
        }
    }

    private static async Task DenyAsync(
        TokenValidatedContext context, SignoraDbContext db, AuditTrail audit, OidcIdentity identity, LoginDenial? denial, CancellationToken ct)
    {
        // Nothing but the audit entry is saved. No tenant: a platform-level entry (database-schema.md §3).
        db.ChangeTracker.Clear();
        audit.Record("auth.login_denied", details: new Dictionary<string, object?>
        {
            ["reason"] = denial,
            ["issuer"] = identity.Issuer,
            ["subject"] = identity.Subject,
            ["email"] = identity.Email,
        });
        await db.SaveChangesAsync(ct);
        context.Response.Redirect(NoAccessUrl(context.Properties?.RedirectUri));
        context.HandleResponse();
    }
}
