using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Signora.Api.Hosting;
using Signora.Core.Audit;
using Signora.Core.Auth;

namespace Signora.Api.Tests;

public sealed class AuditActorTests
{
    private static readonly Guid UserId = Guid.CreateVersion7();
    private static readonly Guid DeviceId = Guid.CreateVersion7();
    private static readonly Guid OrganizationId = Guid.CreateVersion7();

    [Fact]
    public void A_signed_in_user_is_the_actor()
    {
        var context = Request("/api/v1/devices", (SignoraClaimTypes.UserId, UserId), (SignoraClaimTypes.OrganizationId, OrganizationId));

        var actor = HttpAuditActorSource.FromRequest(context);

        Assert.Equal(new AuditActor(ActorType.User, OrganizationId, UserId, null, IPAddress.Parse("10.0.0.2")), actor);
    }

    [Fact]
    public void A_device_token_makes_the_device_the_actor()
    {
        var context = Request("/device/v1/check-in", (SignoraClaimTypes.DeviceId, DeviceId), (SignoraClaimTypes.OrganizationId, OrganizationId));

        var actor = HttpAuditActorSource.FromRequest(context);

        Assert.Equal(ActorType.Device, actor.Type);
        Assert.Equal(DeviceId, actor.DeviceId);
        Assert.Equal(OrganizationId, actor.OrganizationId);
        Assert.Null(actor.UserId);
    }

    [Fact]
    public void A_user_identity_wins_over_the_device_route_group()
    {
        var actor = HttpAuditActorSource.FromRequest(Request("/device/v1/check-in", (SignoraClaimTypes.UserId, UserId)));

        Assert.Equal(ActorType.User, actor.Type);
        Assert.Equal(UserId, actor.UserId);
    }

    [Theory]
    [InlineData("/auth/callback", ActorType.User)]
    [InlineData("/device/v1/pairing", ActorType.Device)]
    public void Without_an_identity_the_route_group_decides(string path, ActorType expected)
    {
        var actor = HttpAuditActorSource.FromRequest(Request(path));

        Assert.Equal(expected, actor.Type);
        Assert.Null(actor.UserId);
        Assert.Null(actor.DeviceId);
        Assert.Null(actor.OrganizationId);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8::1", "2001:db8::1")]
    [InlineData("not an ip", "10.0.0.2")] // falls back to the connection
    public void The_ip_comes_from_cf_connecting_ip(string header, string expected)
    {
        var context = Request("/api/v1/me");
        context.Request.Headers["CF-Connecting-IP"] = header;

        Assert.Equal(IPAddress.Parse(expected), HttpAuditActorSource.FromRequest(context).Ip);
    }

    [Fact]
    public void The_user_agent_is_kept_and_cut_to_its_limit()
    {
        var context = Request("/api/v1/me");
        context.Request.Headers.UserAgent = new string('a', HttpAuditActorSource.MaxUserAgentLength + 10);

        Assert.Equal(HttpAuditActorSource.MaxUserAgentLength, HttpAuditActorSource.FromRequest(context).UserAgent?.Length);
    }

    private static DefaultHttpContext Request(string path, params (string Type, Guid Value)[] claims)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.2");
        if (claims.Length > 0)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                claims.Select(c => new Claim(c.Type, c.Value.ToString())), "test"));
        }

        return context;
    }
}
