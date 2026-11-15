using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Api.Organizations;

/// <summary>api-spec.md §4.1. The organization is always the session's own; there is no id to pass.</summary>
internal static class OrganizationEndpoints
{
    public static RouteGroupBuilder MapOrganizationEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/organization", GetAsync);
        return api;
    }

    private static async Task<IResult> GetAsync(SignoraDbContext db, TenantContext tenant, HttpContext http, CancellationToken ct)
    {
        // organization is a platform table (no tenant filter), so select it by the tenant explicitly.
        var organization = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == tenant.OrganizationId, ct);
        if (organization is null)
        {
            return TypedResults.NotFound();
        }

        http.Response.Headers.ETag = $"\"{organization.Version}\"";
        return TypedResults.Ok(OrganizationResponse.From(organization));
    }
}

internal sealed record OrganizationResponse(
    Guid Id,
    string Name,
    Fit DefaultFit,
    string DefaultBackgroundColor,
    Guid? FallbackAssetId)
{
    public static OrganizationResponse From(Organization o) =>
        new(o.Id, o.Name, o.DefaultFit, o.DefaultBackgroundColor, o.FallbackAssetId);
}
