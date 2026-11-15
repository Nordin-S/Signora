using Microsoft.AspNetCore.Authentication;
using Signora.Api.Hosting;

namespace Signora.Api.Auth;

/// <summary>
/// <c>/auth/login</c> and <c>/auth/logout</c> (api-spec.md §3), on the app host. The callback
/// (<see cref="AuthSetup.CallbackPath"/>) is handled by the OIDC handler itself.
/// </summary>
internal static class AuthEndpoints
{
    public const string LogoutPath = "/auth/logout";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var auth = endpoints.MapGroup("/auth").RequireHost(endpoints.ServiceProvider.GetRequiredService<ApiHosts>().App);

        auth.MapGet("/login", (string? returnUrl) => TypedResults.Challenge(
            new AuthenticationProperties { RedirectUri = LocalReturnUrl(returnUrl) },
            [AuthSetup.OidcScheme]));

        // A form POST from the SPA (a navigation, so the IdP redirect can follow), with the
        // antiforgery token as a form field (AuthSetup.RequireAntiforgery).
        auth.MapPost("/logout", (HttpContext http) => http.User.Identity?.IsAuthenticated == true
            ? (IResult)TypedResults.SignOut(
                new AuthenticationProperties { RedirectUri = AuthSetup.SignedOutPath },
                [AuthSetup.SessionScheme, AuthSetup.OidcScheme])
            : TypedResults.Redirect(AuthSetup.SignedOutPath));

        return endpoints;
    }

    /// <summary>
    /// A path on this site, or <c>/</c>: never another origin (<c>//evil</c>, <c>/\evil</c>), a
    /// control character, or back into <c>/auth</c>.
    /// </summary>
    internal static string LocalReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl)
            || returnUrl[0] != '/'
            || (returnUrl.Length > 1 && returnUrl[1] is '/' or '\\')
            || returnUrl.Any(char.IsControl)
            || returnUrl.Equals("/auth", StringComparison.OrdinalIgnoreCase)
            || returnUrl.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase))
        {
            return "/";
        }

        return returnUrl;
    }
}
