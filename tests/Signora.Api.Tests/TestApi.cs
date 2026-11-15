using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Signora.Api.Tests;

/// <summary>
/// A test server built with the real <see cref="ApiSetup"/> plus endpoints a test maps itself,
/// for behaviour that needs routes the API does not have yet.
/// </summary>
internal static class TestApi
{
    public const string AppHost = "http://app.example.com";
    public const string DeviceHost = "http://device.example.com";

    /// <summary>Nothing listens on port 1, so the database is "down" and fails fast.</summary>
    public const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=signora;Username=signora_app;Timeout=1";

    public static async Task<WebApplication> StartAsync(
        Action<WebApplication>? map = null,
        string environment = "Production",
        bool configureHosts = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Configuration["ConnectionStrings:Signora"] = UnreachableDatabase;
        if (configureHosts)
        {
            builder.Configuration["Signora:Hosts:App"] = "app.example.com";
            builder.Configuration["Signora:Hosts:Device"] = "device.example.com";
        }

        builder.AddSignoraApi();

        var app = builder.Build();
        try
        {
            app.Use(SimulateLocalPort);
            app.UseSignoraApi();
            map?.Invoke(app);

            await app.StartAsync(TestContext.Current.CancellationToken);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// TestServer has no sockets, so take the local port from the request URL the way Kestrel
    /// would report the port it accepted the connection on.
    /// </summary>
    public static Task SimulateLocalPort(HttpContext context, RequestDelegate next)
    {
        context.Connection.LocalPort = context.Request.Host.Port ?? 80;
        return next(context);
    }
}
