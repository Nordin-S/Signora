using Signora.Api.Devices;

namespace Signora.Api.Auth;

/// <summary>
/// <c>/auth/*</c>: 30 / min per client IP (api-spec.md §7). Plain middleware before authentication,
/// because the OIDC handler answers <c>/auth/callback</c> itself, ahead of any endpoint policy.
/// </summary>
internal static class AuthRateLimit
{
    public const int PerIpPerMinute = 30;

    public const string ConfigKey = "Signora:RateLimits:AuthPerMinute";

    /// <summary>
    /// The limit is 30. Only Development reads <see cref="ConfigKey"/>, so the end-to-end tests, which sign
    /// in from one address, can raise it; a bad value stops startup instead of failing the first request.
    /// </summary>
    public static IServiceCollection AddAuthRateLimit(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var permits = PerIpPerMinute;
        if (environment.IsDevelopment() && configuration[ConfigKey] is { Length: > 0 } value)
        {
            permits = int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : throw new InvalidOperationException($"{ConfigKey} must be a positive integer, not '{value}'.");
        }

        return services.AddSingleton(new AuthLimiter(permits));
    }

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
                // A browser navigation (login, callback) ends on the SPA's page; anything else gets the 429.
                if (HttpMethods.IsGet(context.Request.Method))
                {
                    DeviceRateLimits.SetRetryAfter(context.Response, lease);
                    context.Response.Redirect(AuthSetup.SignedOutPath + "?error=rate_limited");
                    return;
                }

                await DeviceRateLimits.WriteRejectionAsync(context, lease);
                return;
            }

            await next(context);
        });
}

internal sealed class AuthLimiter(int permits) : PerMinuteLimiter(permits);
