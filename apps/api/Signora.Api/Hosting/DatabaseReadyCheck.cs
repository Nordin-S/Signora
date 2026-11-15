using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Signora.Core.Data;

namespace Signora.Api.Hosting;

/// <summary>
/// Readiness (api-spec.md §9): the database is reachable and every migration is applied. Runs as
/// signora_app, which can read the migrations history. An exception (unreachable, auth) is
/// reported as unhealthy by the health check service.
/// </summary>
internal sealed class DatabaseReadyCheck(SignoraDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
        return pending.Count == 0
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy($"{pending.Count} migration(s) not applied");
    }
}
