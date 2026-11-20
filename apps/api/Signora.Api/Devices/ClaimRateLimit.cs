using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Signora.Core.Auth;

namespace Signora.Api.Devices;

/// <summary>
/// <c>POST /api/v1/devices/claim</c>: 10 per minute and 50 per day per user (api-spec.md §7), so
/// guessing an open pairing code is out of reach (security.md PAIR-1). Like the device API's
/// policies, it writes its own 429, so no global rejection handler is needed.
/// </summary>
internal static class ClaimRateLimit
{
    public const string Policy = "device-claim";
    public const int PerMinute = 10;
    public const int PerDay = 50;

    public static IServiceCollection AddClaimRateLimit(this IServiceCollection services) =>
        services.AddRateLimiter(options => options.AddPolicy(Policy, new PerUserPolicy()));

    private static FixedWindowRateLimiter Window(int permits, TimeSpan window) => new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = permits,
        Window = window,
        QueueLimit = 0,
    });

    private sealed class PerUserPolicy : IRateLimiterPolicy<string>
    {
        /// <summary>429 <c>rate_limited</c> with <c>Retry-After</c> (api-spec.md §5).</summary>
        public Func<OnRejectedContext, CancellationToken, ValueTask> OnRejected { get; } =
            async (context, _) => await DeviceRateLimits.WriteRejectionAsync(context.HttpContext, context.Lease);

        public RateLimitPartition<string> GetPartition(HttpContext httpContext) => RateLimitPartition.Get(
            httpContext.User.FindFirst(SignoraClaimTypes.UserId)?.Value ?? "",
            _ => RateLimiter.CreateChained(
                Window(PerMinute, TimeSpan.FromMinutes(1)),
                Window(PerDay, TimeSpan.FromDays(1))));
    }
}
