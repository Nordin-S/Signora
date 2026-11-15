namespace Signora.Api.Hosting;

/// <summary>
/// Host names for the two route groups (api-spec intro, infrastructure.md §7). Outside Development
/// both must be configured; in Development both groups also accept <c>localhost</c>.
/// </summary>
internal sealed class ApiHosts
{
    public required string[] App { get; init; }

    public required string[] Device { get; init; }

    public static ApiHosts FromServices(IServiceProvider services)
    {
        var section = services.GetRequiredService<IConfiguration>().GetSection("Signora:Hosts");
        var development = services.GetRequiredService<IHostEnvironment>().IsDevelopment();
        return new ApiHosts
        {
            App = Resolve(section["App"], development, "App"),
            Device = Resolve(section["Device"], development, "Device"),
        };
    }

    private static string[] Resolve(string? host, bool development, string key)
    {
        if (!string.IsNullOrWhiteSpace(host))
        {
            return development ? [host, "localhost"] : [host];
        }

        return development
            ? ["localhost"]
            : throw new InvalidOperationException($"Signora:Hosts:{key} must be set outside Development.");
    }
}
