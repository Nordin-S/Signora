using System.Net;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Signora.Api.Tests;

/// <summary>
/// A test server built with the real <see cref="ApiSetup"/> plus endpoints a test maps itself,
/// for behaviour that needs routes the API does not have yet.
/// </summary>
internal static class TestApi
{
    public const string AppHost = "http://app.example.com";
    public const string DeviceHost = "http://device.example.com";

    /// <summary>The trusted proxy of <c>behindProxy</c> tests: the address its requests come from, and its network.</summary>
    public const string ProxyAddress = "10.0.0.2";
    public const string ProxyNetwork = "10.0.0.0/24";

    public static readonly Guid SignedInUser = Guid.CreateVersion7();
    public static readonly Guid SignedInOrganization = Guid.CreateVersion7();

    /// <summary>Nothing listens on port 1, so the database is "down" and fails fast.</summary>
    public const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=signora;Username=signora_app;Timeout=1";

    /// <summary>The browser-facing origin (Signora:PublicAppUrl); https so the Secure cookies flow.</summary>
    public const string PublicAppUrl = "https://app.example.com";

    /// <summary>Discovery is fetched only on the first challenge; tests that log in point this at <see cref="Auth.MockIdp"/>.</summary>
    public const string UnusedAuthority = "https://idp.example.com/default";

    /// <summary>The default <c>Storage:ServiceUrl</c>.</summary>
    public const string UnusedStorage = "https://storage.example.com";

    /// <param name="connectionString">Defaults to <see cref="UnreachableDatabase"/>.</param>
    /// <param name="testAuth">Adds <see cref="TestAuth"/>, so a request can act as any user and tenant.</param>
    /// <param name="signedIn">
    /// Every request without test headers acts as <see cref="SignedInOrganization"/>: for tests of
    /// /api/v1 behaviour that is not about authentication. Implies <paramref name="testAuth"/>.
    /// </param>
    /// <param name="behindProxy">
    /// Requests come from <see cref="ProxyAddress"/>, and <see cref="ProxyNetwork"/> is the trusted
    /// proxy network, so a <c>CF-Connecting-IP</c> header is honoured. Without it, the connection
    /// has no address and no network is trusted.
    /// </param>
    /// <param name="configure">Runs before the API is added: settings and service overrides.</param>
    /// <param name="webRoot">The SPA build to serve; none by default, as under <c>dotnet run</c>.</param>
    public static async Task<WebApplication> StartAsync(
        Action<WebApplication>? map = null,
        string environment = "Production",
        bool configureHosts = true,
        string? connectionString = null,
        bool testAuth = false,
        bool signedIn = false,
        Action<WebApplicationBuilder>? configure = null,
        string? webRoot = null,
        bool behindProxy = false,
        string? connectionIp = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment, WebRootPath = webRoot });
        builder.WebHost.UseTestServer();
        builder.Configuration["ConnectionStrings:Signora"] = connectionString ?? UnreachableDatabase;
        if (configureHosts)
        {
            builder.Configuration["Signora:Hosts:App"] = "app.example.com";
            builder.Configuration["Signora:Hosts:Device"] = "device.example.com";
        }

        builder.Configuration["Signora:PublicAppUrl"] = PublicAppUrl;
        builder.Configuration["Oidc:Authority"] = UnusedAuthority;
        builder.Configuration["Oidc:ClientId"] = "signora-tests";
        builder.Configuration["Oidc:ClientSecretFile"] = ClientSecretFile.Value;
        // A store nothing listens on: presigning works offline. Tests that need real storage pass
        // GarageFixture.Settings() through configure.
        builder.Configuration["Storage:ServiceUrl"] = UnusedStorage;
        builder.Configuration["Storage:Bucket"] = "signora-media";
        builder.Configuration["Storage:AccessKeyId"] = "GK0123456789abcdef01234567";
        builder.Configuration["Storage:SecretAccessKeyFile"] = StorageSecretFile.Value;
        // appsettings.Development.json is copied next to the tests; bootstrap only where a test asks.
        builder.Configuration["Bootstrap:OrganizationName"] = "";
        builder.Configuration["Bootstrap:OwnerEmail"] = "";
        if (behindProxy)
        {
            builder.Configuration["Signora:ForwardedHeaders:KnownNetworks:0"] = ProxyNetwork;
            connectionIp ??= ProxyAddress;
        }

        configure?.Invoke(builder);

        builder.AddSignoraApi();
        if (connectionString is null)
        {
            // The key ring is in the database; with none, keep it in memory so antiforgery still works
            // and nothing connects to the unreachable one.
            builder.Services.AddOptions<KeyManagementOptions>().Configure(o => o.XmlRepository = new InMemoryXmlRepository());
        }

        if (testAuth || signedIn)
        {
            TestAuth.Add(builder.Services, signedIn ? (SignedInUser, SignedInOrganization) : null);
        }

        var app = builder.Build();
        try
        {
            app.Use(SimulateLocalPort);
            if (connectionIp is not null)
            {
                var address = IPAddress.Parse(connectionIp);
                app.Use((context, next) =>
                {
                    context.Connection.RemoteIpAddress = address;
                    return next(context);
                });
            }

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

    private static readonly Lazy<string> ClientSecretFile = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "oidc_client_secret");
        File.WriteAllText(path, "test-secret\n");
        return path;
    });

    private static readonly Lazy<string> StorageSecretFile = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "storage_secret_key");
        File.WriteAllText(path, "test-storage-secret\n");
        return path;
    });

    /// <summary>
    /// TestServer has no sockets, so take the local port from the request URL the way Kestrel
    /// would report the port it accepted the connection on.
    /// </summary>
    public static Task SimulateLocalPort(HttpContext context, RequestDelegate next)
    {
        context.Connection.LocalPort = context.Request.Host.Port ?? 80;
        return next(context);
    }

    private sealed class InMemoryXmlRepository : IXmlRepository
    {
        private readonly List<XElement> _elements = [];

        public IReadOnlyCollection<XElement> GetAllElements()
        {
            lock (_elements)
            {
                return [.. _elements];
            }
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            lock (_elements)
            {
                _elements.Add(element);
            }
        }
    }
}
