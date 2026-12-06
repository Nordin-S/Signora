using Hangfire;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Signora.Api.Hosting;
using Signora.Core.Data;
using Signora.Core.Storage;

namespace Signora.Api.Media;

internal static class MediaSetup
{
    /// <summary>
    /// Object storage, the media settings and the Hangfire client: the API only enqueues, the worker
    /// runs the jobs. While the build generates the OpenAPI document there are no secret files, so
    /// <see cref="ObjectStorage"/> is registered unresolvable (the generator never calls an endpoint).
    /// </summary>
    public static IServiceCollection AddMedia(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddOptions<MediaSettings>().Bind(configuration.GetSection(MediaSettings.Section))
            .Validate(s => s.MaxUploadBytes > 0, "Media:MaxUploadBytes must be positive.")
            .ValidateOnStart();
        if (OpenApiContract.IsGenerating)
        {
            services.AddSingleton<ObjectStorage>(_ => throw new InvalidOperationException("No object storage while generating the OpenAPI document."));
        }
        else
        {
            services.AddSignoraStorage(configuration, environment.ContentRootPath);
        }

        // Keep the storage settings in step with the worker's (apps/worker/Signora.Worker/Program.cs),
        // so it reads the jobs this client writes. The connection opens on the first enqueue, which
        // installs or upgrades Hangfire's tables when the API starts before the worker
        // (infrastructure.md §3): Hangfire.PostgreSql does it under an advisory lock, idempotently,
        // in the hangfire schema signora_app owns.
        // The client is built from the host's own JobStorage, not through AddHangfire: that writes
        // Hangfire's statics (JobStorage.Current, the log provider of the host that resolved it last),
        // so parallel hosts, as in the tests, would log through each other's disposed LoggerFactory (#113).
        // The serializer settings are static too, but the same for every host.
        var connectionString = DatabaseSetup.GetConnectionString(configuration);
        GlobalConfiguration.Configuration
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings();
        var storageOptions = new PostgreSqlStorageOptions { SchemaName = "hangfire", UseSlidingInvisibilityTimeout = true };
        services.TryAddSingleton<JobStorage>(_ => new PostgreSqlStorage(new NpgsqlConnectionFactory(connectionString, storageOptions), storageOptions));
        services.TryAddSingleton<IBackgroundJobClient>(sp => new BackgroundJobClient(sp.GetRequiredService<JobStorage>()));
        return services;
    }
}
