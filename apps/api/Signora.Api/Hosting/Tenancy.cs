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
    /// 401 <c>unauthenticated</c> without a tenant. Fails closed for every tenant-scoped group,
    /// independent of which authentication scheme ran.
    /// </summary>
    public static TBuilder RequireTenant<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<TenantContext>().OrganizationId is null
                ? TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized)
                : await next(context));
}
