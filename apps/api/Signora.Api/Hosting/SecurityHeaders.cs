namespace Signora.Api.Hosting;

/// <summary>
/// Security headers on every response, and the Content-Security-Policy on HTML (api-spec.md §2,
/// threat WEB-3 in security.md). HSTS is set at Cloudflare, not here.
/// </summary>
internal static class SecurityHeaders
{
    /// <summary>
    /// Outermost, and set when the response starts, so that error responses (the exception
    /// handler clears headers) and short-circuits such as the health port carry them too.
    /// </summary>
    public static WebApplication UseSecurityHeaders(this WebApplication app)
    {
        var policy = ContentSecurityPolicy(app.Configuration);
        app.Use((context, next) =>
        {
            var response = context.Response;
            response.OnStarting(() =>
            {
                response.Headers.XContentTypeOptions = "nosniff";
                response.Headers["Referrer-Policy"] = "no-referrer";
                response.Headers.XFrameOptions = "DENY";
                if (response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
                {
                    response.Headers.ContentSecurityPolicy = policy;
                }

                return Task.CompletedTask;
            });
            return next(context);
        });
        return app;
    }

    /// <summary>
    /// Scripts are strict. Styles allow inline because Radix inserts <c>&lt;style&gt;</c> elements at
    /// runtime. The storage origin serves presigned previews and takes uploads; the IdP origin is
    /// where logout's form POST redirects to.
    /// </summary>
    internal static string ContentSecurityPolicy(IConfiguration configuration)
    {
        var storage = StorageOrigin(configuration) is { } origin ? " " + origin : "";
        var idp = Origin(configuration["Oidc:Authority"]
            ?? throw new InvalidOperationException("Oidc:Authority is not configured."));
        return "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
            + $"img-src 'self' blob:{storage}; media-src 'self' blob:{storage}; connect-src 'self'{storage}; "
            + $"frame-ancestors 'none'; base-uri 'none'; form-action 'self' {idp}";
    }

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
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.GetLeftPart(UriPartial.Authority)
            : throw new InvalidOperationException($"'{url}' is not an absolute http(s) URL.");
}
