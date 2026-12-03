using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Signora.Api.Devices;
using Signora.Api.Hosting;
using Signora.Core.CrossTenant;

namespace Signora.Api.Auth;

/// <summary>
/// Management authentication (api-spec.md §3): an OIDC login (authorization code + PKCE) that ends
/// in the <c>__Host-signora</c> cookie session, role policies and antiforgery for unsafe requests.
/// </summary>
internal static partial class AuthSetup
{
    /// <summary>Picks <see cref="SessionScheme"/> or <see cref="DeviceTokenAuth.SchemeName"/> by route group.</summary>
    public const string DefaultScheme = "signora";
    public const string SessionScheme = "session";
    public const string OidcScheme = "oidc";
    public const string SessionCookie = "__Host-signora";
    public const string AntiforgeryCookie = "__Host-signora-af";

    /// <summary>The antiforgery request token, readable by the SPA, which echoes it in <see cref="XsrfHeader"/>.</summary>
    public const string XsrfCookie = "XSRF-TOKEN";
    public const string XsrfHeader = "X-XSRF-TOKEN";

    public const string CallbackPath = "/auth/callback";
    public const string SignedOutPath = "/signed-out";

    public static IServiceCollection AddSignoraAuth(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var settings = AuthSettings.From(configuration, environment);
        services.AddSingleton(settings);
        services.AddMemoryCache();
        services.AddScoped<LoginBinding>();
        services.AddScoped<SessionLookup>();
        services.AddHostedService<BootstrapOwner>();

        services.AddAuthentication(DefaultScheme)
            // Each route group authenticates with its own scheme only: a session cookie means nothing
            // on the device API, and a device token nothing anywhere else (CLAUDE.md, API).
            .AddPolicyScheme(DefaultScheme, null, options => options.ForwardDefaultSelector = context =>
                context.Request.Path.StartsWithSegments(RouteGroups.DevicePrefix) ? DeviceTokenAuth.SchemeName : SessionScheme)
            .AddCookie(SessionScheme, options =>
            {
                options.Cookie.Name = SessionCookie;
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.Path = "/";
                options.Cookie.IsEssential = true;
                options.ExpireTimeSpan = TimeSpan.FromHours(12);
                options.SlidingExpiration = true;
                options.Events.OnValidatePrincipal = Session.ValidateAsync;
                // The API answers with problem details; the SPA decides where to navigate.
                options.Events.OnRedirectToLogin = context => WriteProblemAsync(context.HttpContext, StatusCodes.Status401Unauthorized);
                options.Events.OnRedirectToAccessDenied = context => WriteProblemAsync(context.HttpContext, StatusCodes.Status403Forbidden);
            })
            .AddOpenIdConnect(OidcScheme, options =>
            {
                options.Authority = settings.Authority;
                options.ClientId = settings.ClientId;
                options.ClientSecret = settings.ClientSecret;
                options.RequireHttpsMetadata = !environment.IsDevelopment();
                options.ResponseType = OpenIdConnectResponseType.Code;
                // GET /auth/callback (api-spec.md §3): a top-level redirect, so SameSite=Lax holds.
                options.ResponseMode = OpenIdConnectResponseMode.Query;
                options.UsePkce = true;
                options.CallbackPath = CallbackPath;
                // Under /auth, so the per-IP limit covers them (api-spec.md §7). The handler's own
                // sign-out redirects are not used (OnRedirectToIdentityProviderForSignOut).
                options.RemoteSignOutPath = "/auth/signout-oidc";
                options.SignedOutCallbackPath = "/auth/signout-callback-oidc";
                options.SignInScheme = SessionScheme;
                options.Scope.Clear();
                options.Scope.Add("openid");
                options.Scope.Add("profile");
                options.Scope.Add("email");
                // The IdP's claim names as sent (sub, email, email_verified), not mapped to URIs.
                options.MapInboundClaims = false;
                // email and email_verified come from the ID token (infrastructure.md §7).
                options.GetClaimsFromUserInfoEndpoint = false;
                // The session needs no IdP tokens; logout passes client_id instead of id_token_hint.
                options.SaveTokens = false;
                options.DisableTelemetry = true;
                options.Events.OnTokenValidated = Login.OnTokenValidatedAsync;
                // Behind the tunnel the request is plain HTTP; the browser-facing origin is configured.
                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    context.ProtocolMessage.RedirectUri = settings.PublicAppUrl + CallbackPath;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToIdentityProviderForSignOut = context =>
                {
                    var message = context.ProtocolMessage;
                    context.HandleResponse();
                    if (string.IsNullOrEmpty(message.IssuerAddress))
                    {
                        // The IdP offers no end-session endpoint: the logout stays local.
                        context.Response.Redirect(SignedOutPath);
                        return Task.CompletedTask;
                    }

                    message.PostLogoutRedirectUri = settings.PublicAppUrl + SignedOutPath;
                    message.ClientId = settings.ClientId;
                    // Redirected here rather than by the handler, which would add a state for its
                    // signed-out callback. The IdP returns straight to the SPA, so no state is read.
                    context.Response.Redirect(message.CreateLogoutRequestUrl());
                    return Task.CompletedTask;
                };
                // Cancelled at the IdP, an expired or replayed callback: back to the SPA, never a 500.
                options.Events.OnRemoteFailure = context =>
                {
                    LogSignInFailed(
                        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AuthSetup)),
                        context.Failure);
                    context.Response.Redirect(SignedOutPath + "?error=sign_in_failed");
                    context.HandleResponse();
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorizationBuilder().AddRolePolicies();

        services.AddAntiforgery(options =>
        {
            options.HeaderName = XsrfHeader;
            options.Cookie.Name = AntiforgeryCookie;
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Path = "/";
        });

        return services;
    }

    /// <summary>
    /// 400 <c>antiforgery_failed</c> for an unsafe <c>/api/v1</c> request, or a signed-in
    /// <c>POST /auth/logout</c>, without a valid token in <see cref="XsrfHeader"/> (or the form field).
    /// </summary>
    public static IApplicationBuilder RequireAntiforgery(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            // IsRequestValidAsync itself passes GET, HEAD, OPTIONS and TRACE.
            var path = context.Request.Path;
            var protectedPath = path.StartsWithSegments(RouteGroups.AppPrefix)
                || (path.Equals(AuthEndpoints.LogoutPath, StringComparison.OrdinalIgnoreCase)
                    && context.User.Identity?.IsAuthenticated == true);

            if (protectedPath
                && !await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
            {
                await TypedResults.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    detail: $"Send the {XsrfCookie} cookie's value in the {XsrfHeader} header.",
                    extensions: new Dictionary<string, object?> { ["code"] = "antiforgery_failed" }).ExecuteAsync(context);
                return;
            }

            await next(context);
        });

    [LoggerMessage(LogLevel.Warning, "OIDC sign-in failed")]
    private static partial void LogSignInFailed(ILogger logger, Exception? exception);

    private static Task WriteProblemAsync(HttpContext context, int status) =>
        TypedResults.Problem(statusCode: status).ExecuteAsync(context);
}
