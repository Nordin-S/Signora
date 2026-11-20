using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Signora.Api.Auth;

namespace Signora.Api.Hosting;

/// <summary>
/// Security headers on every response, and the Content-Security-Policy on HTML (api-spec.md §2,
/// threat WEB-3 in security.md). HSTS is set at Cloudflare, not here.
/// </summary>
internal static partial class SecurityHeaders
{
    /// <summary>
    /// How long an HTML response waits for OIDC discovery, which is cached after the first fetch.
    /// Past that, it goes out without the end-session origin; the fetch carries on for the next one.
    /// </summary>
    private static readonly TimeSpan DiscoveryWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Outermost, and set when the response starts, so that error responses (the exception
    /// handler clears headers) and short-circuits such as the health port carry them too.
    /// </summary>
    public static WebApplication UseSecurityHeaders(this WebApplication app)
    {
        var configuration = app.Configuration;
        // Fail at startup, not on the first page, when the configured origins are not URLs.
        _ = ContentSecurityPolicy(configuration);
        var oidc = app.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SecurityHeaders));
        app.Use((context, next) =>
        {
            var response = context.Response;
            response.OnStarting(async () =>
            {
                response.Headers.XContentTypeOptions = "nosniff";
                response.Headers["Referrer-Policy"] = "no-referrer";
                response.Headers.XFrameOptions = "DENY";
                if (response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
                {
                    var endSession = await EndSessionEndpointAsync(oidc, logger, context.RequestAborted);
                    response.Headers.ContentSecurityPolicy = ContentSecurityPolicy(configuration, endSession);
                }
            });
            return next(context);
        });
        return app;
    }

    /// <summary>
    /// Scripts are strict. Styles allow inline because Radix inserts <c>&lt;style&gt;</c> elements at
    /// runtime. The storage origin serves presigned previews and takes uploads. Logout is a form
    /// POST that redirects to the IdP's end-session endpoint, and browsers apply
    /// <c>form-action</c> to that redirect, so its origin is allowed next to the IdP's.
    /// </summary>
    internal static string ContentSecurityPolicy(IConfiguration configuration, string? endSessionEndpoint = null)
    {
        var storage = StorageOrigin(configuration) is { } origin ? " " + origin : "";
        var idp = Origin(configuration["Oidc:Authority"]
            ?? throw new InvalidOperationException("Oidc:Authority is not configured."));
        var endSession = TryOrigin(endSessionEndpoint) is { } logout && logout != idp ? " " + logout : "";
        return "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
            + $"img-src 'self' blob:{storage}; media-src 'self' blob:{storage}; connect-src 'self'{storage}; "
            + $"frame-ancestors 'none'; base-uri 'none'; form-action 'self' {idp}{endSession}";
    }

    /// <summary>From the discovery document the OIDC handler caches; null while it cannot be read.</summary>
    private static async Task<string?> EndSessionEndpointAsync(
        IOptionsMonitor<OpenIdConnectOptions> oidc, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            var manager = oidc.Get(AuthSetup.OidcScheme).ConfigurationManager
                ?? throw new InvalidOperationException("The OIDC handler has no configuration manager.");
            // Not cancelled with this request: the fetch is shared, and the next page uses its result.
            var discovery = await manager.GetConfigurationAsync(CancellationToken.None).WaitAsync(DiscoveryWait, cancellationToken);
            return discovery.EndSessionEndpoint;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogDiscoveryUnavailable(logger, e);
            return null;
        }
    }

    [LoggerMessage(LogLevel.Warning, "OIDC discovery is unavailable; the CSP form-action lists the authority's origin only")]
    private static partial void LogDiscoveryUnavailable(ILogger logger, Exception exception);

    /// <summary>
    /// The origin of presigned URLs: the service URL with path-style addressing (the default), the
    /// bucket as a subdomain of it otherwise. None until storage is configured (media arrives in M2).
    /// </summary>
    private static string? StorageOrigin(IConfiguration configuration)
    {
        if (configuration["Storage:ServiceUrl"] is not { Length: > 0 } serviceUrl)
        {
            return null;
        }

        var origin = Origin(serviceUrl);
        if (configuration.GetValue("Storage:ForcePathStyle", defaultValue: true))
        {
            return origin;
        }

        var bucket = configuration["Storage:Bucket"] is { Length: > 0 } name
            ? name
            : throw new InvalidOperationException("Storage:Bucket is not configured.");
        var uri = new Uri(origin);
        return $"{uri.Scheme}://{bucket}.{uri.Authority}";
    }

    private static string Origin(string url) =>
        TryOrigin(url) ?? throw new InvalidOperationException($"'{url}' is not an absolute http(s) URL.");

    private static string? TryOrigin(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;
}
