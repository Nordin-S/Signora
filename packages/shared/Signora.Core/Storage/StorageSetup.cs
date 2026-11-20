using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Signora.Core.Storage;

/// <summary>Registers <see cref="ObjectStorage"/> for the API and the worker.</summary>
public static class StorageSetup
{
    /// <summary>Reads the <c>Storage:*</c> settings now, so a missing one fails at startup.</summary>
    public static IServiceCollection AddSignoraStorage(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = StorageSettings.From(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(provider => new ObjectStorage(settings, provider.GetRequiredService<TimeProvider>()));
        return services;
    }
}
