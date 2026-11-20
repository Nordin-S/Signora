using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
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

    /// <summary>
    /// <c>POST /device/v1/token</c>: 20 / min per key fingerprint, charged by the endpoint only once
    /// the signature verifies.
    /// </summary>
    public const int TokenPerKeyPerMinute = 20;

    /// <summary>
    /// Every <c>/device/v1</c> request per client IP, before authentication, so a flood of bogus
    /// bearer tokens cannot each cost a database lookup. Above the endpoint limits combined.
    /// </summary>
    public const int DeviceHostPerIpPerMinute = 3000;

    public static IServiceCollection AddDeviceRateLimits(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddSingleton<AuditWindows>();
        services.AddSingleton<KeyFingerprintLimiter>();
        services.AddSingleton<DeviceHostLimiter>();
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

    /// <summary>
    /// <see cref="DeviceHostPerIpPerMinute"/> for every <c>/device/v1</c> request. Runs before
    /// authentication; the endpoint policies run after it.
    /// </summary>
    public static IApplicationBuilder UseDeviceHostRateLimit(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments(RouteGroups.DevicePrefix))
            {
                await next(context);
                return;
            }

            using var lease = context.RequestServices.GetRequiredService<DeviceHostLimiter>().Acquire(ClientIpKey(context));
            if (!lease.IsAcquired)
            {
                await WriteRejectionAsync(context, lease);
                return;
            }

            await next(context);
        });

    internal static FixedWindowRateLimiterOptions PerMinute(int permits) =>
        new() { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 };

    /// <summary>
    /// The partition key of a client: its IPv4 address, or its IPv6 /64, because one client usually
    /// holds a whole /64 and could otherwise rotate through it (api-spec.md §7).
    /// </summary>
    internal static string ClientIpKey(HttpContext context)
    {
        var ip = HttpAuditActorSource.ClientIp(context);
        if (ip is null)
        {
            return string.Empty;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return ip.ToString();
        }

        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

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
    /// Audits <c>device.pairing_rejected</c> once per client IP (IPv6: /64) per hour; later hits in the
    /// window go to the application log only, so a flood cannot fill the append-only log (security.md PAIR-12).
    /// </summary>
    private static async ValueTask OnPairingRejectedAsync(OnRejectedContext context, CancellationToken ct)
    {
        var http = context.HttpContext;
        var ip = ClientIpKey(http);
        await AuditWindows.RecordOnceAsync(http, "device.pairing_rejected", ip, audit => audit.Record("device.pairing_rejected"), ct);
        LogPairingRejected(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DeviceRateLimits)), ip);
        await WriteRejectionAsync(http, context.Lease);
    }

    [LoggerMessage(LogLevel.Warning, "Pairing rate limit hit for {ClientIp}")]
    private static partial void LogPairingRejected(ILogger logger, string clientIp);

    private sealed class Policy(
        Func<HttpContext, RateLimitPartition<string>> partition,
        Func<OnRejectedContext, CancellationToken, ValueTask> onRejected) : IRateLimiterPolicy<string>
    {
        public Func<OnRejectedContext, CancellationToken, ValueTask> OnRejected => onRejected;

        public RateLimitPartition<string> GetPartition(HttpContext httpContext) => partition(httpContext);
    }
}

/// <summary>A fixed one-minute window per key, for limits the rate limiting middleware cannot apply.</summary>
internal abstract class PerMinuteLimiter(int permits) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(
        key => RateLimitPartition.GetFixedWindowLimiter(key, _ => DeviceRateLimits.PerMinute(permits)));

    public RateLimitLease Acquire(string key) => _limiter.AttemptAcquire(key);

    public void Dispose() => _limiter.Dispose();
}

/// <summary>
/// <c>POST /device/v1/token</c> per key fingerprint (api-spec.md §7). The fingerprint is in the
/// body, which the rate limiting middleware never reads, so the endpoint asks this limiter.
/// </summary>
internal sealed class KeyFingerprintLimiter() : PerMinuteLimiter(DeviceRateLimits.TokenPerKeyPerMinute);

/// <summary>Every <c>/device/v1</c> request per client IP, before authentication (api-spec.md §7).</summary>
internal sealed class DeviceHostLimiter() : PerMinuteLimiter(DeviceRateLimits.DeviceHostPerIpPerMinute);

/// <summary>
/// Audit entries recorded at most once per key per hour (api-spec.md §6: <c>device.pairing_rejected</c>
/// per client IP, <c>device.token_denied</c> per credential). In memory, like the rate limits: one
/// API process.
/// </summary>
internal sealed partial class AuditWindows(IMemoryCache cache)
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();

    /// <summary>
    /// Records the entry unless one was recorded for this action and key within the window. The
    /// window is claimed before saving, so concurrent requests write one row, and given back if
    /// the save fails, so a failure suppresses nothing. A failed save is logged, never thrown: the
    /// response (a 429 or 403) matters more than its audit row.
    /// </summary>
    public static async Task RecordOnceAsync(HttpContext http, string action, string key, Func<AuditTrail, AuditLog> record, CancellationToken ct)
    {
        var services = http.RequestServices;
        var windows = services.GetRequiredService<AuditWindows>();
        if (!windows.TryOpen(action, key))
        {
            return;
        }

        var db = services.GetRequiredService<SignoraDbContext>();
        var row = record(services.GetRequiredService<AuditTrail>());
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception exception) when (exception is DbUpdateException or DbException)
        {
            db.Entry(row).State = EntityState.Detached;
            windows.Close(action, key);
            LogAuditFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger<AuditWindows>(), action, exception);
        }
    }

    /// <summary>True for the first call per action and key in the window: record the entry then.</summary>
    public bool TryOpen(string action, string key)
    {
        var cacheKey = CacheKey(action, key);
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

    /// <summary>Gives a window back after its entry could not be saved.</summary>
    public void Close(string action, string key) => cache.Remove(CacheKey(action, key));

    private static (string, string, string) CacheKey(string action, string key) => (nameof(AuditWindows), action, key);

    [LoggerMessage(LogLevel.Error, "Could not write the audit entry {Action}")]
    private static partial void LogAuditFailed(ILogger logger, string action, Exception exception);
}
