using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Data;
using Signora.Core.Devices;

namespace Signora.Core.CrossTenant;

/// <summary>
/// Recurring job, hourly (database-schema.md §4.1): <c>pending</c> and <c>delivered</c> commands
/// become <c>expired</c> once their <c>expires_at</c> has passed, across every organization. The
/// update re-checks the status while it locks each row, so a result that arrives meanwhile wins.
/// </summary>
public sealed partial class ExpireCommands(SignoraDbContext db, TimeProvider time, ILogger<ExpireCommands> logger)
{
    public const string JobId = nameof(ExpireCommands);
    public const string Cron = "15 * * * *";

    public async Task RunAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();

        var expired = await db.DeviceCommands.IgnoreQueryFilters([SignoraDbContext.TenantFilter])
            .Where(c => (c.Status == DeviceCommandStatus.Pending || c.Status == DeviceCommandStatus.Delivered) && c.ExpiresAt <= now)
            .ExecuteUpdateAsync(
                u => u.SetProperty(c => c.Status, DeviceCommandStatus.Expired).SetProperty(c => c.CompletedAt, now),
                ct);

        LogExpired(logger, expired);
    }

    [LoggerMessage(LogLevel.Information, "Expired {Commands} unanswered commands")]
    private static partial void LogExpired(ILogger logger, int commands);
}
