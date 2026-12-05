using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Signora.Api.Devices;
using Signora.Core.Auth;

namespace Signora.Api.Hosting;

/// <summary>
/// <c>/api/v1/*</c>: 600 / min per user (api-spec.md §7, security.md WEB-9). A policy on the management route
/// group, so it runs with the other limiters after authorization: an unauthenticated request is a 401, not
/// a counted request. An endpoint with its own policy (the device claim) is not counted here.
/// </summary>
internal static class ApiUserRateLimit
{
    public const string Policy = "api-user";
    public const int PerMinute = 600;

    public const string ConfigKey = "Signora:RateLimits:ApiPerMinute";

    /// <summary>
    /// The limit is 600. Only Development reads <see cref="ConfigKey"/>, so the end-to-end tests, which run
    /// one user through many requests, can raise it; a bad value stops startup.
    /// </summary>
    public static IServiceCollection AddApiUserRateLimit(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var permits = PerMinute;
        if (environment.IsDevelopment() && configuration[ConfigKey] is { Length: > 0 } value)
        {
            permits = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : throw new InvalidOperationException($"{ConfigKey} must be a positive integer, not '{value}'.");
        }

        return services.AddRateLimiter(options => options.AddPolicy(Policy, new PerUserPolicy(permits)));
    }

    private sealed class PerUserPolicy(int permits) : IRateLimiterPolicy<string>
    {
        /// <summary>429 <c>rate_limited</c> with <c>Retry-After</c> (api-spec.md §5).</summary>
        public Func<OnRejectedContext, CancellationToken, ValueTask> OnRejected { get; } =
            async (context, _) => await DeviceRateLimits.WriteRejectionAsync(context.HttpContext, context.Lease);

        public RateLimitPartition<string> GetPartition(HttpContext httpContext) => RateLimitPartition.GetFixedWindowLimiter(
            httpContext.User.FindFirst(SignoraClaimTypes.UserId)?.Value ?? "",
            _ => DeviceRateLimits.PerMinute(permits));
    }
}
