using Signora.Api.Devices;

namespace Signora.Api.Auth;

/// <summary>
/// <c>/auth/*</c>: 30 / min per client IP (api-spec.md §7). Plain middleware before authentication,
/// because the OIDC handler answers <c>/auth/callback</c> itself, ahead of any endpoint policy.
/// </summary>
internal static class AuthRateLimit
{
    public const int PerIpPerMinute = 30;

    public static IServiceCollection AddAuthRateLimit(this IServiceCollection services) =>
        services.AddSingleton<AuthLimiter>();

    public static IApplicationBuilder UseAuthRateLimit(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/auth"))
            {
                await next(context);
                return;
            }

            using var lease = context.RequestServices.GetRequiredService<AuthLimiter>().Acquire(DeviceRateLimits.ClientIpKey(context));
            if (!lease.IsAcquired)
            {
                await DeviceRateLimits.WriteRejectionAsync(context, lease);
                return;
            }

            await next(context);
        });
}

/// <summary>The limit is configurable only so the end-to-end tests, which sign in from one address, can raise it.</summary>
internal sealed class AuthLimiter(IConfiguration configuration)
    : PerMinuteLimiter(configuration.GetValue("Signora:RateLimits:AuthPerMinute", AuthRateLimit.PerIpPerMinute));
