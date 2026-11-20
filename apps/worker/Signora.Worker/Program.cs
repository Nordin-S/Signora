using Hangfire;
using Hangfire.PostgreSql;
using Signora.Core.CrossTenant;
using Signora.Core.Data;

var builder = Host.CreateApplicationBuilder(args);

// Same database, own `hangfire` schema (technical-blueprint.md, stack table). The schema is created by the database init script and
// owned by signora_app, so Hangfire installs and upgrades its tables there at startup.
var connectionString = DatabaseSetup.GetConnectionString(builder.Configuration);
builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UsePostgreSqlStorage(
        options => options.UseNpgsqlConnection(connectionString),
        new PostgreSqlStorageOptions { SchemaName = "hangfire" }));
builder.Services.AddHangfireServer();
builder.Services.AddSignoraDatabase(builder.Configuration);

var host = builder.Build();

// Maintenance jobs (database-schema.md §4.1). Hangfire runs each in its own DI scope, so a job gets
// its own DbContext; recurring schedules are UTC.
var recurring = host.Services.GetRequiredService<IRecurringJobManager>();
recurring.AddOrUpdate<PruneAuthArtifacts>(PruneAuthArtifacts.JobId, job => job.RunAsync(CancellationToken.None), PruneAuthArtifacts.Cron);
recurring.AddOrUpdate<PruneHeartbeats>(PruneHeartbeats.JobId, job => job.RunAsync(CancellationToken.None), PruneHeartbeats.Cron);

host.Run();
