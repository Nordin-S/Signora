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
            UserId: isDevice ? null : userId,
            DeviceId: deviceId,
            Ip: ClientIp(context),
            UserAgent: userAgent.Length == 0 ? null : userAgent[..Math.Min(userAgent.Length, MaxUserAgentLength)]);
    }

    /// <summary>
    /// The connection's address, which the forwarded-headers middleware has already replaced by the
    /// proxy's client header when the connection came from a trusted proxy (<see cref="ClientIpSetup"/>).
    /// </summary>
    internal static IPAddress? ClientIp(HttpContext context) => context.Connection.RemoteIpAddress;

    private static Guid? GuidClaim(System.Security.Claims.ClaimsPrincipal user, string type) =>
        Guid.TryParse(user.FindFirst(type)?.Value, out var id) ? id : null;
}
