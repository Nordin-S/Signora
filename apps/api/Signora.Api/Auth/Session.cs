using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;
using Signora.Core.Auth;
using Signora.Core.CrossTenant;

namespace Signora.Api.Auth;

/// <summary>
/// The management session (api-spec.md §3). The cookie holds only the user and organization IDs;
/// the role and platform flag are re-read from the database on every request, cached for
/// <see cref="AccessCacheDuration"/>, so a demotion or removal applies within that time.
/// </summary>
internal static class Session
{
    public static readonly TimeSpan AccessCacheDuration = TimeSpan.FromSeconds(60);

    public static ClaimsPrincipal CreatePrincipal(Guid userId, Guid organizationId) =>
        new(new ClaimsIdentity(
            [
                new Claim(SignoraClaimTypes.UserId, userId.ToString()),
                new Claim(SignoraClaimTypes.OrganizationId, organizationId.ToString()),
                // A stable unique ID binds antiforgery tokens to the user; without one they are
                // bound to all claims, so a role change would invalidate them.
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            ],
            AuthSetup.SessionScheme));

    /// <summary>
    /// Cookie <c>OnValidatePrincipal</c>: adds the current role, or ends the session when the user
    /// is disabled or no longer a member. The added claims live for this request only.
    /// </summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal!;
        if (!Guid.TryParse(principal.FindFirst(SignoraClaimTypes.UserId)?.Value, out var userId)
            || !Guid.TryParse(principal.FindFirst(SignoraClaimTypes.OrganizationId)?.Value, out var organizationId))
        {
            await RejectAsync(context);
            return;
        }

        var services = context.HttpContext.RequestServices;
        var cache = services.GetRequiredService<IMemoryCache>();
        var key = (nameof(SessionAccess), userId, organizationId);
        if (!cache.TryGetValue(key, out SessionAccess? access))
        {
            access = await services.GetRequiredService<SessionLookup>()
                .FindAsync(userId, organizationId, context.HttpContext.RequestAborted);
            if (access is null)
            {
                await RejectAsync(context);
                return;
            }

            cache.Set(key, access, AccessCacheDuration);
        }

        var identity = CreatePrincipal(userId, organizationId).Identities.Single();
        identity.AddClaim(new Claim(SignoraClaimTypes.Role, RolePolicies.ClaimValue(access!.Role)));
        if (access.IsPlatformAdmin)
        {
            identity.AddClaim(new Claim(SignoraClaimTypes.PlatformAdmin, "true"));
        }

        context.ReplacePrincipal(new ClaimsPrincipal(identity));
    }

    private static async Task RejectAsync(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(AuthSetup.SessionScheme);
    }
}
