using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Signora.Api.Auth;
using Signora.Api.Devices;
using Signora.Api.Hosting;
using Signora.Core.Auth;

namespace Signora.Api.Tests;

/// <summary>
/// A test-only scheme standing in for the session: the request names its user, organization and
/// role in headers, and the principal carries the same claims a validated session does.
/// </summary>
internal sealed class TestAuth(IOptionsMonitor<TestAuth.TestAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<TestAuth.TestAuthOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string UserHeader = "X-Test-User";
    public const string OrganizationHeader = "X-Test-Organization";

    /// <summary>Optional; the session's role claim. Defaults to owner.</summary>
    public const string RoleHeader = "X-Test-Role";

    /// <summary>Optional; present: the session carries the platform-admin claim.</summary>
    public const string PlatformAdminHeader = "X-Test-Platform-Admin";

    /// <param name="defaultIdentity">Used for requests without the test headers; null: anonymous.</param>
    public static void Add(IServiceCollection services, (Guid User, Guid Organization)? defaultIdentity = null) =>
        services.AddAuthentication(SchemeName).AddScheme<TestAuthOptions, TestAuth>(SchemeName, o =>
        {
            o.Default = defaultIdentity;
            // As in production (AuthSetup): the device API authenticates device tokens only, so its
            // requests get their tenant from the token.
            o.ForwardDefaultSelector = context =>
                context.Request.Path.StartsWithSegments(RouteGroups.DevicePrefix) ? DeviceTokenAuth.SchemeName : null;
        });

    /// <summary>
    /// Real antiforgery tokens for <paramref name="userId"/>, as <c>GET /api/v1/me</c> hands them
    /// out: the cookie token as a cookie, the request token in the header.
    /// </summary>
    public static void AddAntiforgery(HttpRequestMessage request, WebApplication app, Guid userId)
    {
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Scheme = "https";
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], SchemeName));
        var tokens = app.Services.GetRequiredService<IAntiforgery>().GetTokens(context);
        request.Headers.Add("Cookie", $"{AuthSetup.AntiforgeryCookie}={tokens.CookieToken}");
        request.Headers.Add(AuthSetup.XsrfHeader, tokens.RequestToken);
    }

    public static void SignIn(System.Net.Http.Headers.HttpRequestHeaders headers, Guid userId, Guid organizationId)
    {
        headers.Add(UserHeader, userId.ToString());
        headers.Add(OrganizationHeader, organizationId.ToString());
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string user, organization;
        if (Request.Headers.TryGetValue(UserHeader, out var userHeader) && Request.Headers.TryGetValue(OrganizationHeader, out var organizationHeader))
        {
            (user, organization) = (userHeader.ToString(), organizationHeader.ToString());
        }
        else if (Options.Default is { } fallback)
        {
            (user, organization) = (fallback.User.ToString(), fallback.Organization.ToString());
        }
        else
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var role = Request.Headers.TryGetValue(RoleHeader, out var roleHeader) ? roleHeader.ToString() : "owner";
        var claims = new List<Claim>
        {
            new(SignoraClaimTypes.UserId, user),
            new(SignoraClaimTypes.OrganizationId, organization),
            new(SignoraClaimTypes.Role, role),
            new(ClaimTypes.NameIdentifier, user),
        };
        if (Request.Headers.ContainsKey(PlatformAdminHeader))
        {
            claims.Add(new Claim(SignoraClaimTypes.PlatformAdmin, "true"));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    internal sealed class TestAuthOptions : AuthenticationSchemeOptions
    {
        public (Guid User, Guid Organization)? Default { get; set; }
    }
}
