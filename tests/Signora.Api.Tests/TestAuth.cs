using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Signora.Core.Auth;

namespace Signora.Api.Tests;

/// <summary>
/// A test-only scheme standing in for the session (#10): the request names its user and
/// organization in headers, and the principal carries the same claims the session will.
/// </summary>
internal sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string UserHeader = "X-Test-User";
    public const string OrganizationHeader = "X-Test-Organization";

    public static void Add(IServiceCollection services) =>
        services.AddAuthentication(SchemeName).AddScheme<AuthenticationSchemeOptions, TestAuth>(SchemeName, null);

    public static void SignIn(System.Net.Http.Headers.HttpRequestHeaders headers, Guid userId, Guid organizationId)
    {
        headers.Add(UserHeader, userId.ToString());
        headers.Add(OrganizationHeader, organizationId.ToString());
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(UserHeader, out var user) || !Request.Headers.TryGetValue(OrganizationHeader, out var organization))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(SignoraClaimTypes.UserId, user.ToString()),
                new Claim(SignoraClaimTypes.OrganizationId, organization.ToString()),
            ],
            SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
