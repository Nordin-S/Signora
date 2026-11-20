using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Data;

namespace Signora.Core.CrossTenant;

/// <summary>
/// Recurring job, every 15 minutes (database-schema.md §4.1): deletes expired access tokens,
/// consumed or expired challenges, and pairings left unclaimed for 24 hours. Tokens belong to
/// every organization, hence CrossTenant.
/// </summary>
public sealed partial class PruneAuthArtifacts(SignoraDbContext db, TimeProvider time, ILogger<PruneAuthArtifacts> logger)
{
    public const string JobId = nameof(PruneAuthArtifacts);
    public const string Cron = "*/15 * * * *";

    private static readonly TimeSpan UnclaimedPairingRetention = TimeSpan.FromHours(24);

    public async Task RunAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var pairingCutoff = now - UnclaimedPairingRetention;

        var tokens = await db.DeviceAccessTokens.IgnoreQueryFilters([SignoraDbContext.TenantFilter])
            .Where(t => t.ExpiresAt <= now)
            .ExecuteDeleteAsync(ct);
        var challenges = await db.DeviceAuthChallenges
            .Where(c => c.ConsumedAt != null || c.ExpiresAt <= now)
            .ExecuteDeleteAsync(ct);
        var pairings = await db.DevicePairings
            .Where(p => p.ClaimedAt == null && p.CreatedAt < pairingCutoff)
            .ExecuteDeleteAsync(ct);

        LogPruned(logger, tokens, challenges, pairings);
    }

    [LoggerMessage(LogLevel.Information, "Pruned {Tokens} access tokens, {Challenges} challenges and {Pairings} pairings")]
    private static partial void LogPruned(ILogger logger, int tokens, int challenges, int pairings);
}
