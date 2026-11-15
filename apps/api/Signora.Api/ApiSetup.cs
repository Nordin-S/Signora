using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Signora.Api.Errors;
using Signora.Api.Hosting;

namespace Signora.Api;

/// <summary>Service registration and the middleware pipeline shared by every API host.</summary>
internal static class ApiSetup
{
    /// <summary>Internal health port (api-spec §9). Never routed by the tunnel.</summary>
    public const int HealthPort = 8081;

    public static WebApplicationBuilder AddSignoraApi(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(ApiHosts.FromServices);
        builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = Problems.Customize);
        // Readiness checks (database, migrations, storage) are added with those dependencies.
        builder.Services.AddHealthChecks();
        return builder;
    }

    public static WebApplication UseSignoraApi(this WebApplication app)
    {
        // Resolve now so a missing host name fails at startup, not on the first request.
        var hosts = app.Services.GetRequiredService<ApiHosts>();

        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            // Malformed bodies and oversized requests keep their 400/413; everything else is a 500.
            StatusCodeSelector = exception => exception is BadHttpRequestException bad
                ? bad.StatusCode
                : StatusCodes.Status500InternalServerError,
        });
        app.UseStatusCodePages();

        // Matched on the connection's local port, not the Host header, which clients control.
        app.UseHealthChecks("/health/live", HealthPort, new HealthCheckOptions { Predicate = _ => false });
        app.UseHealthChecks("/health/ready", HealthPort);

        app.MapGet("/healthz", () => "ok").RequireHost(hosts.App);

        return app;
    }
}
