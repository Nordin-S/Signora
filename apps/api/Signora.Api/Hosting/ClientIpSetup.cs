using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace Signora.Api.Hosting;

/// <summary>
/// The one place that decides the client IP (api-spec.md §2, security.md B3). The forwarded-headers
/// middleware rewrites <c>Connection.RemoteIpAddress</c> from a configured header, but only on a
/// connection from a trusted network; everything else reads <c>RemoteIpAddress</c> and nothing
/// reads the header itself.
/// </summary>
internal static partial class ClientIpSetup
{
    public const string DefaultHeader = "CF-Connecting-IP";

    public static IServiceCollection AddClientIp(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Signora:ForwardedHeaders");
        var header = section["Header"] is { Length: > 0 } name ? name : DefaultHeader;
        // A blank entry (an empty environment value) is no entry. A non-blank invalid CIDR fails at startup: a silently ignored proxy would key every client by the proxy.
        var networks = section.GetSection("KnownNetworks").Get<string[]>()?.Where(n => !string.IsNullOrWhiteSpace(n)).Select(System.Net.IPNetwork.Parse).ToList() ?? [];

        services.Configure<ForwardedHeadersOptions>(options =>
        {
            // With no known proxy the middleware would trust every connection, so no network means no forwarding.
            options.ForwardedHeaders = networks.Count == 0 ? ForwardedHeaders.None : ForwardedHeaders.XForwardedFor;
            options.ForwardedForHeaderName = header;
            // The defaults trust loopback; the header is honoured only from what is configured.
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            foreach (var network in networks)
            {
                options.KnownIPNetworks.Add(network);
            }
        });
        return services;
    }

    /// <summary>
    /// Without a trusted network every request is keyed by the proxy's own address, so all clients share
    /// one rate-limit partition and the audit log records the proxy. Not fatal: Development and a
    /// deployment that is reached directly have no proxy.
    /// </summary>
    public static void WarnWithoutTrustedNetwork(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment()
            && app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value.ForwardedHeaders == ForwardedHeaders.None)
        {
            NoTrustedNetwork(app.Logger);
        }
    }

    [LoggerMessage(LogLevel.Warning, "No trusted proxy network is configured (Signora:ForwardedHeaders:KnownNetworks): the client IP is the connection address. Behind a proxy, every client then shares one rate-limit partition.")]
    private static partial void NoTrustedNetwork(ILogger logger);
}
