using Microsoft.AspNetCore.Mvc;
using Signora.Api.Auth;
using Signora.Core.Organizations;

namespace Signora.Api.Hosting;

/// <summary>
/// The two route groups. Each is bound to its host name, so a management route requested on the
/// device host (or the reverse) finds no endpoint and returns 404 (api-spec intro).
/// </summary>
internal static class RouteGroups
{
    public const string AppPrefix = "/api/v1";
    public const string DevicePrefix = "/device/v1";

    /// <summary>
    /// Management API, session auth. Every endpoint needs at least <see cref="Role.Viewer"/>; an
    /// endpoint raises that with <see cref="RolePolicies.RequireMinimumRole"/>. The contract lists the
    /// problems every endpoint can return: the session's 401, the role's 403, the per-user limit's 429 and, on unsafe methods,
    /// the 400 <c>antiforgery_failed</c> from <see cref="AuthSetup.RequireAntiforgery"/>.
    /// </summary>
    public static RouteGroupBuilder MapAppApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(AppPrefix)
            .RequireHost(endpoints.ServiceProvider.GetRequiredService<ApiHosts>().App)
            .RequireMinimumRole(Role.Viewer)
            .RequireRateLimiting(ApiUserRateLimit.Policy)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        ((IEndpointConventionBuilder)group).Add(endpoint =>
        {
            if (endpoint.Metadata.OfType<IHttpMethodMetadata>().SelectMany(m => m.HttpMethods).Any(IsUnsafe))
            {
                endpoint.Metadata.Add(new ProducesResponseTypeMetadata(
                    StatusCodes.Status400BadRequest, typeof(ProblemDetails), ["application/problem+json"]));
            }
        });
        return group;
    }

    private static bool IsUnsafe(string method) =>
        !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method));

    /// <summary>Device API, device-token auth.</summary>
    public static RouteGroupBuilder MapDeviceApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGroup(DevicePrefix).RequireHost(endpoints.ServiceProvider.GetRequiredService<ApiHosts>().Device);
}
