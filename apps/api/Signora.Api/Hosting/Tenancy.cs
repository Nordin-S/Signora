using Signora.Core.Auth;
using Signora.Core.Tenancy;

namespace Signora.Api.Hosting;

/// <summary>
/// Sets the request's <see cref="TenantContext"/> from the authenticated principal: the management
/// session or the device access token both carry <see cref="SignoraClaimTypes.OrganizationId"/>
/// (database-schema.md §3, step 1). An anonymous request has no tenant.
/// </summary>
internal static class Tenancy
{
    public static IApplicationBuilder UseTenant(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            var user = context.User;
            if (Guid.TryParse(user.FindFirst(SignoraClaimTypes.OrganizationId)?.Value, out var organizationId))
            {
                var isPlatformAdmin = user.HasClaim(SignoraClaimTypes.PlatformAdmin, "true");
                context.RequestServices.GetRequiredService<TenantContext>().Set(organizationId, isPlatformAdmin);
            }

            return next(context);
        });

    /// <summary>
    /// 401 <c>unauthenticated</c> for any <c>/api/v1</c> request without a tenant, before routing to
    /// an endpoint: before model binding, and for every kind of endpoint (or none). Fails closed
    /// independent of which authentication scheme ran.
    /// </summary>
    public static IApplicationBuilder RequireTenantForAppApi(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(RouteGroups.AppPrefix)
                && context.RequestServices.GetRequiredService<TenantContext>().OrganizationId is null)
            {
                await TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized).ExecuteAsync(context);
                return;
            }

            await next(context);
        });
}
