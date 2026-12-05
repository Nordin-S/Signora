using Hangfire;
using Hangfire.PostgreSql;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Storage;
using Signora.Worker;

var builder = Host.CreateApplicationBuilder(args);

// Same database, own `hangfire` schema (technical-blueprint.md, stack table). The schema is created by the database init script and
// owned by signora_app, so Hangfire installs and upgrades its tables there at startup. The API enqueues
// with the same settings (apps/api/Signora.Api/Media/MediaSetup.cs): keep them in step.
var connectionString = DatabaseSetup.GetConnectionString(builder.Configuration);
builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UsePostgreSqlStorage(
        options => options.UseNpgsqlConnection(connectionString),
        // Sliding: a transcode can run for hours (infrastructure.md §4.1), longer than the fixed
        // 30-minute invisibility timeout, after which another fetch would run the job again.
        new PostgreSqlStorageOptions { SchemaName = "hangfire", UseSlidingInvisibilityTimeout = true }));
// One server per queue (infrastructure.md §4.2): media work never delays maintenance, and the other way round.
builder.Services.AddHangfireServer(options =>
{
    options.ServerName = WorkerLiveness.MediaServerName;
    options.Queues = ["media"];
    options.WorkerCount = builder.Configuration.GetValue("Media:WorkerCount", 1);
});
builder.Services.AddHangfireServer(options =>
{
    // default: jobs enqueued without a queue attribute.
    options.ServerName = WorkerLiveness.MaintenanceServerName;
    options.Queues = ["maintenance", "default"];
    options.WorkerCount = 1;
});
builder.Services.AddSignoraDatabase(builder.Configuration);
builder.Services.AddScoped<PendingAssignmentResolver>();
builder.Services.AddSignoraStorage(builder.Configuration, builder.Environment.ContentRootPath);
builder.Services.AddSingleton(MediaProcessingSettings.From(builder.Configuration));
builder.Services.AddHostedService<RecurringJobRegistration>();
// Touches the file the compose health check reads, while both Hangfire servers beat (infrastructure.md §3).
var livenessFile = builder.Configuration["Worker:LivenessFile"] ?? Path.Combine(Path.GetTempPath(), "worker-alive");
builder.Services.AddHostedService(services => new WorkerLiveness(
    services.GetRequiredService<JobStorage>(), TimeProvider.System, livenessFile, services.GetRequiredService<ILogger<WorkerLiveness>>()));

var host = builder.Build();
host.Run();
