using System.Data.Common;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Signora.Api.Hosting;
using Signora.Core.Audit;
using Signora.Core.Auth;
using Signora.Core.Data;

namespace Signora.Api.Devices;

/// <summary>
/// The device API's rate limits (api-spec.md §7, security.md PAIR-6, PAIR-7, TOK-7). Sized for a
/// site with 25 unclaimed screens behind one NAT. Each policy writes its own 429, so the limits stay
/// independent of other route groups' policies.
/// </summary>
internal static partial class DeviceRateLimits
{
    /// <summary><c>POST /device/v1/pairing</c>: 120 / hour per client IP, burst 30.</summary>
    public const string Pairing = "device-pairing";

    /// <summary><c>POST /device/v1/token/challenge</c> and <c>/token</c> together: 900 / min per client IP.</summary>
    public const string TokenExchange = "device-token-exchange";

    /// <summary>Token-authenticated <c>/device/v1</c> endpoints: 120 / min per device.</summary>
    public const string PerDevice = "device";

    /// <summary><c>POST /device/v1/token</c>: 20 / min per key fingerprint, applied by the endpoint once it has read the body.</summary>
    public const int TokenPerKeyPerMinute = 20;

    public static IServiceCollection AddDeviceRateLimits(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddSingleton<AuditWindows>();
        services.AddSingleton<KeyFingerprintLimiter>();
        services.AddRateLimiter(options =>
        {
            options.AddPolicy(Pairing, new Policy(
                context => RateLimitPartition.GetTokenBucketLimiter(ClientIpKey(context), _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = 30,
                    TokensPerPeriod = 1,
                    ReplenishmentPeriod = TimeSpan.FromSeconds(30),
                    QueueLimit = 0,
                }),
                OnPairingRejectedAsync));
            options.AddPolicy(TokenExchange, new Policy(
                context => RateLimitPartition.GetFixedWindowLimiter(ClientIpKey(context), _ => PerMinute(900)),
                OnRejectedAsync));
            options.AddPolicy(PerDevice, new Policy(
                context => context.User.FindFirst(SignoraClaimTypes.DeviceId)?.Value is { } deviceId
                    ? RateLimitPartition.GetFixedWindowLimiter(deviceId, _ => PerMinute(120))
                    : RateLimitPartition.GetNoLimiter(string.Empty),
                OnRejectedAsync));
        });
        return services;
    }

    private static FixedWindowRateLimiterOptions PerMinute(int permits) =>
        new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };

    private static string ClientIpKey(HttpContext context) =>
        HttpAuditActorSource.ClientIp(context)?.ToString() ?? string.Empty;

    /// <summary>429 <c>rate_limited</c> with <c>Retry-After</c> in whole seconds (api-spec.md §5).</summary>
    public static Task WriteRejectionAsync(HttpContext context, RateLimitLease lease)
    {
        SetRetryAfter(context.Response, lease);
        return TypedResults.Problem(statusCode: StatusCodes.Status429TooManyRequests).ExecuteAsync(context);
    }

    public static void SetRetryAfter(HttpResponse response, RateLimitLease lease)
    {
        var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : TimeSpan.FromMinutes(1);
        response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
    }

    private static async ValueTask OnRejectedAsync(OnRejectedContext context, CancellationToken ct) =>
        await WriteRejectionAsync(context.HttpContext, context.Lease);

    /// <summary>
    /// Audits <c>device.pairing_rejected</c> once per client IP per hour; later hits in the window go
    /// to the application log only, so a flood cannot fill the append-only log (security.md PAIR-12).
    /// </summary>
    private static async ValueTask OnPairingRejectedAsync(OnRejectedContext context, CancellationToken ct)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DeviceRateLimits));
        var ip = ClientIpKey(http);
        if (services.GetRequiredService<AuditWindows>().TryOpen("device.pairing_rejected", ip))
        {
            try
            {
                services.GetRequiredService<AuditTrail>().Record("device.pairing_rejected");
                await services.GetRequiredService<SignoraDbContext>().SaveChangesAsync(ct);
            }
            catch (Exception exception) when (exception is DbUpdateException or DbException)
            {
                // The 429 matters more than its audit row; the log keeps the event.
                LogAuditFailed(logger, exception);
            }
        }

        LogPairingRejected(logger, ip);
        await WriteRejectionAsync(http, context.Lease);
    }

    [LoggerMessage(LogLevel.Warning, "Pairing rate limit hit for {ClientIp}")]
    private static partial void LogPairingRejected(ILogger logger, string clientIp);

    [LoggerMessage(LogLevel.Error, "Could not write the audit entry for a rejected pairing")]
    private static partial void LogAuditFailed(ILogger logger, Exception exception);

    private sealed class Policy(
        Func<HttpContext, RateLimitPartition<string>> partition,
        Func<OnRejectedContext, CancellationToken, ValueTask> onRejected) : IRateLimiterPolicy<string>
    {
        public Func<OnRejectedContext, CancellationToken, ValueTask> OnRejected => onRejected;

        public RateLimitPartition<string> GetPartition(HttpContext httpContext) => partition(httpContext);
    }
}

/// <summary>
/// <c>POST /device/v1/token</c> per key fingerprint (api-spec.md §7). The fingerprint is in the
/// body, which the rate limiting middleware never reads, so the endpoint asks this limiter.
/// </summary>
internal sealed class KeyFingerprintLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(
        fingerprint => RateLimitPartition.GetFixedWindowLimiter(fingerprint, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = DeviceRateLimits.TokenPerKeyPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    public RateLimitLease Acquire(string keyFingerprint) => _limiter.AttemptAcquire(keyFingerprint);

    public void Dispose() => _limiter.Dispose();
}

/// <summary>
/// Audit entries recorded at most once per key per hour (api-spec.md §6: <c>device.pairing_rejected</c>
/// per client IP, <c>device.token_denied</c> per credential). In memory, like the rate limits: one
/// API process.
/// </summary>
internal sealed class AuditWindows(IMemoryCache cache)
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();

    /// <summary>True for the first call per action and key in the window: record the entry then.</summary>
    public bool TryOpen(string action, string key)
    {
        var cacheKey = (nameof(AuditWindows), action, key);
        lock (_gate)
        {
            if (cache.TryGetValue(cacheKey, out _))
            {
                return false;
            }

            cache.Set(cacheKey, true, Window);
            return true;
        }
    }
}
