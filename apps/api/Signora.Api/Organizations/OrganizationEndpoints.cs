using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Organizations;

namespace Signora.Api.Organizations;

/// <summary>api-spec.md §4.1. The organization is always the session's own; there is no id to pass.</summary>
internal static class OrganizationEndpoints
{
    public static RouteGroupBuilder MapOrganizationEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/organization", GetAsync).ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    private static async Task<Results<Ok<OrganizationResponse>, ProblemHttpResult>> GetAsync(SignoraDbContext db, HttpContext http, CancellationToken ct)
    {
        var organization = await db.CurrentOrganization.AsNoTracking().SingleOrDefaultAsync(ct);
        if (organization is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);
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
