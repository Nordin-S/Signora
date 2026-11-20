using Hangfire;
using Hangfire.PostgreSql;
using Signora.Core.Data;
using Signora.Worker;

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
builder.Services.AddHostedService<RecurringJobRegistration>();

var host = builder.Build();
host.Run();
