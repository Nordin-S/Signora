using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Signora.Core.Tenancy;

namespace Signora.Core.Data;

/// <summary>Registers <see cref="SignoraDbContext"/> for the API and the worker.</summary>
public static class DatabaseSetup
{
    /// <summary>
    /// <c>ConnectionStrings:Signora</c> plus, when set, the password read from
    /// <c>Database:PasswordFile</c> (infrastructure.md §3: no secret in an environment variable).
    /// Development puts the password straight into the connection string instead.
    /// </summary>
    public static string GetConnectionString(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Signora");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings:Signora is not configured.");
        }

        // Npgsql probes for libgssapi_krb5 on every connection unless GSS encryption is off, and logs an error
        // where the library is missing (the api image). We never use Kerberos.
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { GssEncryptionMode = GssEncryptionMode.Disable };
        var passwordFile = configuration["Database:PasswordFile"];
        if (!string.IsNullOrEmpty(passwordFile))
        {
            // Secret files usually end with a newline.
            builder.Password = File.ReadAllText(passwordFile).TrimEnd('\r', '\n');
        }

        return builder.ConnectionString;
    }

    public static IServiceCollection AddSignoraDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = GetConnectionString(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<TimestampInterceptor>();
        services.AddScoped<TenantContext>();
        services.AddDbContext<SignoraDbContext>((provider, options) => Configure(
            options, connectionString, provider.GetRequiredService<TimestampInterceptor>()));
        return services;
    }

    /// <summary>The one place the provider and conventions are set: DI, tests and design time.</summary>
    public static DbContextOptionsBuilder Configure(
        DbContextOptionsBuilder options,
        string connectionString,
        TimestampInterceptor timestamps) =>
        options
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(timestamps, Tenants);

    /// <summary>Stateless: it reads the tenant from the context it intercepts.</summary>
    private static readonly TenantInterceptor Tenants = new();
}
