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
    /// session's 401 and the role's 403 on every endpoint.
    /// </summary>
    public static RouteGroupBuilder MapAppApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGroup(AppPrefix)
            .RequireHost(endpoints.ServiceProvider.GetRequiredService<ApiHosts>().App)
            .RequireMinimumRole(Role.Viewer)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

    /// <summary>Device API, device-token auth.</summary>
    public static RouteGroupBuilder MapDeviceApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGroup(DevicePrefix).RequireHost(endpoints.ServiceProvider.GetRequiredService<ApiHosts>().Device);
}
