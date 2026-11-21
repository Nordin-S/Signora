using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Signora.Core.Storage;

/// <summary>Registers <see cref="ObjectStorage"/> for the API and the worker.</summary>
public static class StorageSetup
{
    /// <summary>
    /// Reads the <c>Storage:*</c> settings now, so a missing one fails at startup. A relative
    /// <c>Storage:SecretAccessKeyFile</c> is resolved against <paramref name="contentRootPath"/>.
    /// </summary>
    public static IServiceCollection AddSignoraStorage(
        this IServiceCollection services, IConfiguration configuration, string? contentRootPath = null)
    {
        var settings = StorageSettings.From(configuration, contentRootPath);
        services.AddSingleton(_ => new ObjectStorage(settings));
        return services;
    }
}
