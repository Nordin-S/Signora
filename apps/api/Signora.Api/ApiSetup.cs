using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Signora.Api.Advertisements;
using Signora.Api.Auth;
using Signora.Api.Campaigns;
using Signora.Api.Dashboard;
using Signora.Api.Devices;
using Signora.Api.Errors;
using Signora.Api.Hosting;
using Signora.Api.Media;
using Signora.Api.Organizations;
using Signora.Api.Playlists;
using Signora.Api.Releases;
using Signora.Core.Audit;
using Signora.Core.Data;

namespace Signora.Api;

/// <summary>Service registration and the middleware pipeline shared by every API host.</summary>
internal static class ApiSetup
{
    /// <summary>
    /// Internal health port (api-spec §9). Never routed by the tunnel. Kestrel listens on it via
    /// <c>Urls</c> in appsettings.json (8080 + 8081) or the launch profile in development (5080 + 8081).
    /// </summary>
    public const int HealthPort = 8081;

    /// <summary>1 MB (api-spec.md §2).</summary>
    public const long MaxRequestBodyBytes = 1024 * 1024;

    /// <summary>Every <c>/device/v1</c> response (api-spec.md §2): not cached, not reused unvalidated, never transformed.</summary>
    public const string DeviceCacheControl = "private, no-cache, no-transform";

    public static WebApplicationBuilder AddSignoraApi(this WebApplicationBuilder builder)
    {
        builder.AddOpenApiContract();
        builder.Services.AddClientIp(builder.Configuration);
        builder.Services.AddSingleton(ApiHosts.FromServices);
        builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = Problems.Customize);
        builder.Services.AddSignoraDatabase(builder.Configuration);
        // The key ring behind the session, OIDC state and antiforgery cookies (database-schema.md §2.10).
        builder.Services.AddSignoraDataProtection();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<IAuditActorSource, HttpAuditActorSource>();
        builder.Services.AddScoped<AuditTrail>();
        builder.Services.AddSignoraAuth(builder.Configuration, builder.Environment);
        builder.Services.AddDeviceTokenAuth();
        builder.Services.AddDeviceRateLimits();
        builder.Services.AddAuthRateLimit(builder.Configuration, builder.Environment);
        builder.Services.AddApiUserRateLimit(builder.Configuration, builder.Environment);
        builder.Services.AddDevices(builder.Configuration);
        builder.Services.AddCheckIn(builder.Configuration);
        builder.Services.AddMedia(builder.Configuration, builder.Environment);
        // api-spec.md §2: 1 MB on JSON bodies (security.md DEV-7). An endpoint that takes more
        // (/device/v1/logs) raises its own limit.
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = MaxRequestBodyBytes);
        // api-spec.md §2: camelCase (the default) and snake_case enum values, as stored. Numbers
        // are JSON numbers only; the web default would also accept "5", and the contract would say so.
        // Enums are names only: an integer would bind to any value, defined or not, and fail the
        // database's CHECK instead of returning 400.
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false));
            options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
        });
        // Storage joins readiness with the media pipeline.
        builder.Services.AddHealthChecks()
            .AddCheck<DatabaseReadyCheck>("database", timeout: TimeSpan.FromSeconds(5));
        return builder;
    }

    public static WebApplication UseSignoraApi(this WebApplication app)
    {
        // Resolve now so a missing host name fails at startup, not on the first request.
        var hosts = app.Services.GetRequiredService<ApiHosts>();

        // First: everything below reads the client IP from Connection.RemoteIpAddress.
        app.UseForwardedHeaders();
        app.WarnWithoutTrustedNetwork();
        app.UseSecurityHeaders();
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            // Malformed bodies and oversized requests keep their 400/413; a transiently failing object
            // store is a 503 storage_unavailable (api-spec.md §5); everything else is a 500.
            StatusCodeSelector = exception => exception switch
            {
                BadHttpRequestException bad => bad.StatusCode,
                _ when Problems.IsStorageUnavailable(exception) => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status500InternalServerError,
            },
        });
        app.UseStatusCodePages();

        // Matched on the connection's local port, not the Host header, which clients control.
        app.UseHealthChecks("/health/live", HealthPort, new HealthCheckOptions { Predicate = _ => false });
        app.UseHealthChecks("/health/ready", HealthPort);
        // Nothing else is served on the health port.
        app.Use((context, next) =>
        {
            if (context.Connection.LocalPort != HealthPort)
            {
                return next(context);
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });

        // Browsers reach the API over HTTPS only: TLS ends at Cloudflare's edge and cloudflared
        // forwards plain HTTP. In Development, http://localhost is a secure context to browsers
        // too, so Secure cookies work there. Antiforgery refuses Secure cookies on a non-HTTPS request.
        app.Use((context, next) =>
        {
            context.Request.Scheme = Uri.UriSchemeHttps;
            return next(context);
        });

        app.MapGet("/healthz", () => "ok").RequireHost(hosts.App).ExcludeFromDescription();

        // api-spec.md §2: API responses are never cached by shared caches, nor reused unvalidated. Device
        // responses are also never transformed: a proxy that compresses the manifest weakens its ETag (#165).
        app.Use((context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(RouteGroups.DevicePrefix))
            {
                context.Response.Headers.CacheControl = DeviceCacheControl;
            }
            else if (context.Request.Path.StartsWithSegments(RouteGroups.AppPrefix))
            {
                context.Response.Headers.CacheControl = "private, no-cache";
            }

            return next(context);
        });

        // Before authentication, so bogus device tokens are limited before they cost a lookup.
        app.UseDeviceHostRateLimit();
        app.UseAuthRateLimit();
        app.UseAuthentication();
        app.UseTenant();
        app.RequireTenantForAppApi();
        app.RequireAntiforgery();
        app.UseAuthorization();
        // After authorization: an unauthenticated request is a 401, not a counted request, and
        // the per-device and per-user limits know who is asking.
        app.UseRateLimiter();

        app.MapAuthEndpoints();
        app.MapAppApi()
            .MapMeEndpoints()
            .MapOrganizationEndpoints()
            .MapDeviceEndpoints()
            .MapDeviceCommandEndpoints()
            .MapAdvertisementEndpoints()
            .MapPlaylistEndpoints()
            .MapCampaignEndpoints()
            .MapDeployEndpoints()
            .MapDeploymentEndpoints()
            .MapDashboardEndpoints()
            .MapMediaEndpoints()
            .MapReleaseEndpoints();
        app.MapDeviceApi()
            .MapDeviceAuthEndpoints();
        app.MapDeviceApi()
            .RequireDeviceToken()
            .MapCheckInEndpoint()
            .MapDeviceSyncEndpoints()
            .MapDeviceMediaEndpoints()
            .MapDeviceReleaseEndpoint()
            .MapDevicePlaybackEndpoints()
            .MapDeviceLogsEndpoint();
        app.MapSpa(hosts);

        return app;
    }
}
