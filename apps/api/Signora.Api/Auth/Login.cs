using Microsoft.AspNetCore.Authentication.OpenIdConnect;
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
        var result = await services.GetRequiredService<LoginBinding>().BindAsync(identity, ct);

        if (result is { User: { } user, Membership: { } membership })
        {
            // The entry belongs to the organization signed in to, and its actor is the user.
            services.GetRequiredService<TenantContext>().Set(membership.OrganizationId, user.IsPlatformAdmin);
            context.Principal = Session.CreatePrincipal(user.Id, membership.OrganizationId);
            context.HttpContext.User = context.Principal;
            audit.Record("auth.login", "app_user", user.Id, result.Bound
                ? new Dictionary<string, object?> { ["bound"] = true, ["issuer"] = identity.Issuer }
                : null);
            await db.SaveChangesAsync(ct);
            return;
        }

        // Nothing but the audit entry is saved. No tenant: a platform-level entry (database-schema.md §3).
        db.ChangeTracker.Clear();
        audit.Record("auth.login_denied", details: new Dictionary<string, object?>
        {
            ["reason"] = result.Denial,
            ["issuer"] = identity.Issuer,
            ["subject"] = identity.Subject,
            ["email"] = identity.Email,
        });
        await db.SaveChangesAsync(ct);
        context.Response.Redirect(NoAccessPath);
        context.HandleResponse();
    }
}
