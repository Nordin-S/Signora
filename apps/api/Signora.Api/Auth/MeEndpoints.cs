using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Organizations;

namespace Signora.Api.Auth;

/// <summary><c>GET /api/v1/me</c> (api-spec.md §4.1): who is signed in, and the antiforgery token.</summary>
internal static class MeEndpoints
{
    public static RouteGroupBuilder MapMeEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/me", GetAsync);
        return api;
    }

    private static async Task<Results<Ok<MeResponse>, ProblemHttpResult>> GetAsync(SignoraDbContext db, HttpContext http, IAntiforgery antiforgery, CancellationToken ct)
    {
        var userId = Guid.Parse(http.User.FindFirst(SignoraClaimTypes.UserId)!.Value);
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new MeUser(u.Id, u.Email, u.DisplayName, u.IsPlatformAdmin))
            .SingleOrDefaultAsync(ct);
        var organization = await db.CurrentOrganization.AsNoTracking()
            .Select(o => new MeOrganization(o.Id, o.Name))
            .SingleOrDefaultAsync(ct);
        // The session validation found the membership, so this only happens in a race with a
        // deletion: a session that points at nothing is no session.
        if (user is null || organization is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized);
        }

        // The request token goes into a cookie the SPA can read (api-spec.md §3); the cookie token
        // it is checked against stays HttpOnly. A response carrying tokens is never stored:
        // antiforgery would force (and warn about) these headers otherwise.
        http.Response.Headers.CacheControl = "no-cache, no-store";
        http.Response.Headers.Pragma = "no-cache";
        var tokens = antiforgery.GetAndStoreTokens(http);
        http.Response.Cookies.Append(AuthSetup.XsrfCookie, tokens.RequestToken!, new CookieOptions
        {
            HttpOnly = false,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
        });

        return TypedResults.Ok(new MeResponse(user, organization, RolePolicies.RoleOf(http.User)!.Value));
    }
}

internal sealed record MeResponse(MeUser User, MeOrganization Organization, Role Role);

internal sealed record MeUser(Guid Id, string Email, string? DisplayName, bool IsPlatformAdmin);

internal sealed record MeOrganization(Guid Id, string Name);
