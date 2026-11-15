using System.Net;
using Signora.Core.Audit;
using Signora.Core.Auth;

namespace Signora.Api.Hosting;

/// <summary>
/// The audit actor of the current request. The identity comes from the principal's claims; without
/// one (a denied login, a rejected pairing), the route group decides between a user and a device.
/// </summary>
internal sealed class HttpAuditActorSource(IHttpContextAccessor accessor) : IAuditActorSource
{
    /// <summary>Longer user agents are cut; the column has no limit, the dashboard does.</summary>
    internal const int MaxUserAgentLength = 512;

    public AuditActor Current => FromRequest(
        accessor.HttpContext ?? throw new InvalidOperationException("No current HTTP request to audit."));

    internal static AuditActor FromRequest(HttpContext context)
    {
        var user = context.User;
        var userId = GuidClaim(user, SignoraClaimTypes.UserId);
        var deviceId = GuidClaim(user, SignoraClaimTypes.DeviceId);
        // An identity decides; only an anonymous request falls back to its route group.
        var isDevice = deviceId is not null
            || (userId is null && context.Request.Path.StartsWithSegments(RouteGroups.DevicePrefix));
        var userAgent = context.Request.Headers.UserAgent.ToString();

        return new AuditActor(
            isDevice ? ActorType.Device : ActorType.User,
            OrganizationId: GuidClaim(user, SignoraClaimTypes.OrganizationId),
            UserId: isDevice ? null : userId,
            DeviceId: deviceId,
            Ip: ClientIp(context),
            UserAgent: userAgent.Length == 0 ? null : userAgent[..Math.Min(userAgent.Length, MaxUserAgentLength)]);
    }

    /// <summary>
    /// <c>CF-Connecting-IP</c>, trusted because only cloudflared reaches the API (api-spec.md §2).
    /// Without it (local development), the connection's address.
    /// </summary>
    private static IPAddress? ClientIp(HttpContext context) =>
        IPAddress.TryParse(context.Request.Headers["CF-Connecting-IP"].ToString(), out var ip)
            ? ip
            : context.Connection.RemoteIpAddress;

    private static Guid? GuidClaim(System.Security.Claims.ClaimsPrincipal user, string type) =>
        Guid.TryParse(user.FindFirst(type)?.Value, out var id) ? id : null;
}
