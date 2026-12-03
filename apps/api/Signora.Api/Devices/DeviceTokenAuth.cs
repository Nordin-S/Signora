using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Signora.Core.Auth;
using Signora.Core.CrossTenant;

namespace Signora.Api.Devices;

/// <summary>
/// Device access tokens (sync-protocol.md §3.3, decision D4): <c>Authorization: Bearer &lt;token&gt;</c>,
/// looked up by its SHA-256 and joined to an active credential on every request, so revocation is
/// immediate. The principal carries the device and its organization, and the request's tenant
/// comes from it. A scheme of its own, never the management session (CLAUDE.md, API).
/// </summary>
internal sealed class DeviceTokenAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, TimeProvider time)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "device";
    public const string PolicyName = "device";

    /// <summary>15 minutes (sync-protocol.md §3.3).</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    /// <summary>32 random bytes as unpadded base64url.</summary>
    private const int TokenLength = 43;

    private const string TokenInvalid = "token_invalid";
    private const string TokenExpired = "token_expired";

    /// <summary>A new token and the hash stored for it.</summary>
    public static (string Token, byte[] Hash) NewToken()
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return (token, Hash(token));
    }

    /// <summary>sha256 of the base64url string's ASCII bytes, exactly as sent (database-schema.md §2.2).</summary>
    public static byte[] Hash(string token) => SHA256.HashData(Encoding.ASCII.GetBytes(token));

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        // Pairing and the token exchange are anonymous: a bearer token there is ignored, so it
        // can neither cost a lookup nor set a tenant the token exchange then contradicts.
        if (header.Length == 0 || Context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return AuthenticateResult.NoResult();
        }

        const string prefix = "Bearer ";
        var token = header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? header[prefix.Length..].Trim() : string.Empty;
        // Shape first: anything else is no token of ours, and never reaches the database.
        if (token.Length != TokenLength || !Base64Url.IsValid(token))
        {
            return AuthenticateResult.Fail(TokenInvalid);
        }

        var access = await Context.RequestServices.GetRequiredService<DeviceAuthLookup>()
            .FindTokenAsync(Hash(token), Context.RequestAborted);
        if (access is null)
        {
            return AuthenticateResult.Fail(TokenInvalid);
        }

        if (access.ExpiresAt <= time.GetUtcNow())
        {
            return AuthenticateResult.Fail(TokenExpired);
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(SignoraClaimTypes.DeviceId, access.DeviceId.ToString()),
                new Claim(SignoraClaimTypes.OrganizationId, access.OrganizationId.ToString()),
            ],
            SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    /// <summary>401 <c>token_invalid</c> or <c>token_expired</c>: the agent refreshes its token on either (sync-protocol.md §3.3).</summary>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync();
        var code = result.Failure?.Message == TokenExpired ? TokenExpired : TokenInvalid;
        Response.Headers.WWWAuthenticate = "Bearer";
        await TypedResults.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            extensions: new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(Context);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(Context);
}

internal static class DeviceTokenAuthExtensions
{
    public static IServiceCollection AddDeviceTokenAuth(this IServiceCollection services)
    {
        services.AddScoped<DeviceAuthLookup>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, DeviceTokenAuth>(DeviceTokenAuth.SchemeName, null);
        services.AddAuthorizationBuilder().AddPolicy(DeviceTokenAuth.PolicyName, policy => policy
            .AddAuthenticationSchemes(DeviceTokenAuth.SchemeName)
            .RequireClaim(SignoraClaimTypes.DeviceId));
        return services;
    }

    /// <summary>
    /// For the token-authenticated part of the device API: a valid access token, and the
    /// per-device rate limit (api-spec.md §7). Pairing and the token exchange stay anonymous.
    /// </summary>
    public static RouteGroupBuilder RequireDeviceToken(this RouteGroupBuilder group) =>
        group.RequireAuthorization(DeviceTokenAuth.PolicyName)
            .RequireRateLimiting(DeviceRateLimits.PerDevice)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
}
