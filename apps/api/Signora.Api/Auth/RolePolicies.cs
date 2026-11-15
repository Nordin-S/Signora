using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Signora.Core.Auth;
using Signora.Core.Organizations;

namespace Signora.Api.Auth;

/// <summary>
/// One policy per role, cumulative: a policy admits its role and every higher one (api-spec.md §3.1).
/// The management route group requires <see cref="Role.Viewer"/>; endpoints raise it with
/// <see cref="RequireMinimumRole"/>.
/// </summary>
internal static class RolePolicies
{
    public static string Name(Role minimum) => "role:" + ClaimValue(minimum);

    /// <summary>The <see cref="SignoraClaimTypes.Role"/> value: the role as stored (<c>owner</c>).</summary>
    public static string ClaimValue(Role role) => JsonNamingPolicy.SnakeCaseLower.ConvertName(role.ToString());

    public static Role? RoleOf(ClaimsPrincipal user) =>
        Enum.TryParse<Role>(user.FindFirst(SignoraClaimTypes.Role)?.Value, ignoreCase: true, out var role) ? role : null;

    public static AuthorizationBuilder AddRolePolicies(this AuthorizationBuilder builder)
    {
        foreach (var role in Enum.GetValues<Role>())
        {
            builder.AddPolicy(Name(role), policy => policy.RequireAssertion(context => RoleOf(context.User) >= role));
        }

        return builder;
    }

    public static TBuilder RequireMinimumRole<TBuilder>(this TBuilder builder, Role minimum)
        where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization(Name(minimum));
}
