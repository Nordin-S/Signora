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
internal sealed class TestAuth(IOptionsMonitor<TestAuth.TestAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<TestAuth.TestAuthOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string UserHeader = "X-Test-User";
    public const string OrganizationHeader = "X-Test-Organization";

    /// <param name="defaultIdentity">Used for requests without the test headers; null: anonymous.</param>
    public static void Add(IServiceCollection services, (Guid User, Guid Organization)? defaultIdentity = null) =>
        services.AddAuthentication(SchemeName).AddScheme<TestAuthOptions, TestAuth>(SchemeName, o => o.Default = defaultIdentity);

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

        var identity = new ClaimsIdentity(
            [
                new Claim(SignoraClaimTypes.UserId, user),
                new Claim(SignoraClaimTypes.OrganizationId, organization),
            ],
            SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    internal sealed class TestAuthOptions : AuthenticationSchemeOptions
    {
        public (Guid User, Guid Organization)? Default { get; set; }
    }
}
