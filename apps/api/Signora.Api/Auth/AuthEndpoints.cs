using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Signora.Api.Hosting;

namespace Signora.Api.Auth;

/// <summary>
/// <c>/auth/login</c> and <c>/auth/logout</c> (api-spec.md §3), on the app host. The callback
/// (<see cref="AuthSetup.CallbackPath"/>) is handled by the OIDC handler itself.
/// </summary>
internal static partial class AuthEndpoints
{
    public const string LogoutPath = "/auth/logout";

    /// <summary>The only <c>prompt</c> value <c>/auth/login</c> accepts; anything else is ignored.</summary>
    internal const string SelectAccountPrompt = "select_account";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Browser navigations, not API calls: left out of the OpenAPI contract.
        var auth = endpoints.MapGroup("/auth")
            .RequireHost(endpoints.ServiceProvider.GetRequiredService<ApiHosts>().App)
            .ExcludeFromDescription();

        auth.MapGet("/login", (string? returnUrl, string? prompt) => TypedResults.Challenge(
            new OpenIdConnectChallengeProperties
            {
                RedirectUri = LocalReturnUrl(returnUrl),
                // Fixed allow-list: the query value itself is never sent to the IdP (#249).
                Prompt = prompt == SelectAccountPrompt ? SelectAccountPrompt : null,
            },
            [AuthSetup.OidcScheme]));

        // A form POST from the SPA (a navigation, so the IdP redirect can follow), with the
        // antiforgery token as a form field (AuthSetup.RequireAntiforgery).
        auth.MapPost("/logout", LogoutAsync);

        return endpoints;
    }

    /// <summary>
    /// Ends the session here first, then redirects to the IdP's end-session endpoint. That redirect
    /// is best effort: an unreachable IdP must not leave the session alive behind a 500.
    /// </summary>
    private static async Task<IResult> LogoutAsync(HttpContext http, ILoggerFactory loggers)
    {
        if (http.User.Identity?.IsAuthenticated != true)
        {
            return TypedResults.Redirect(AuthSetup.SignedOutPath);
        }

        await http.SignOutAsync(AuthSetup.SessionScheme);
        try
        {
            // The OIDC events build the redirect (AuthSetup): to the IdP, or straight to /signed-out.
            await http.SignOutAsync(AuthSetup.OidcScheme);
            return TypedResults.Empty;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogIdpSignOutFailed(loggers.CreateLogger(typeof(AuthEndpoints)), e);
            return TypedResults.Redirect(AuthSetup.SignedOutPath);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Signed out locally; the IdP end-session redirect failed")]
    private static partial void LogIdpSignOutFailed(ILogger logger, Exception exception);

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
