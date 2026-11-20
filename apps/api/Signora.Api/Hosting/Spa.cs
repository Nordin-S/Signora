using Microsoft.Net.Http.Headers;

namespace Signora.Api.Hosting;

/// <summary>
/// The built SPA (blueprint D2), served from the web root on the app host only: <c>wwwroot</c> in
/// the image, the Vite build in end-to-end runs. Without one (<c>dotnet run</c> next to
/// <c>npm run dev</c>, and most tests) nothing is mapped, and SPA paths return 404. Files and
/// client-side routes are endpoints, so both match the host with <c>RequireHost</c>, like the APIs.
/// </summary>
internal static class Spa
{
    /// <summary>
    /// Client-side routes: any path without a file extension, except under the prefixes the server
    /// owns, where an unknown path stays a 404. The regex never sees <c>/</c> (no value), so that is mapped on its own.
    /// </summary>
    private const string ClientRoute = "{*path:nonfile:regex(^(?!(api|device|auth|health)(/|$)))}";

    /// <summary>
    /// api-spec.md §2: Vite's content-hashed assets under <c>/assets</c> are immutable; anything else,
    /// <c>index.html</c> above all, is revalidated so a deploy shows up on the next load.
    /// </summary>
    private static readonly StaticFileOptions Files = new()
    {
        OnPrepareResponse = context => context.Context.Response.Headers.CacheControl =
            context.Context.Request.Path.StartsWithSegments("/assets")
                ? "public, max-age=31536000, immutable"
                : CacheControlHeaderValue.NoCacheString,
    };

    public static WebApplication MapSpa(this WebApplication app, ApiHosts hosts)
    {
        if (!Directory.Exists(app.Environment.WebRootPath))
        {
            return app;
        }

        // The static file middleware serves only requests without an endpoint, so clear the one
        // that routed here (as MapFallbackToFile does). A missing file ends in a 404.
        var files = ((IEndpointRouteBuilder)app).CreateApplicationBuilder();
        files.Use(next => context =>
        {
            context.SetEndpoint(null);
            return next(context);
        });
        files.UseStaticFiles(Files);
        app.MapMethods("{**path:file}", [HttpMethods.Get, HttpMethods.Head], files.Build())
            .RequireHost(hosts.App)
            .ExcludeFromDescription();

        app.MapFallbackToFile("/", "index.html", Files).RequireHost(hosts.App);
        app.MapFallbackToFile(ClientRoute, "index.html", Files).RequireHost(hosts.App);
        return app;
    }
}
