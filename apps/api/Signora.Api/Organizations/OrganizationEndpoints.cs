using System.Text.RegularExpressions;
using Hangfire;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Api.Auth;
using Signora.Api.Hosting;
using Signora.Core.Audit;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;

namespace Signora.Api.Organizations;

/// <summary>api-spec.md §4.1. The organization is always the session's own; there is no id to pass.</summary>
internal static partial class OrganizationEndpoints
{
    public static RouteGroupBuilder MapOrganizationEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/organization", GetAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapPatch("/organization", UpdateAsync).RequireMinimumRole(Role.Owner)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        return api;
    }

    private static async Task<Results<Ok<OrganizationResponse>, ProblemHttpResult>> GetAsync(SignoraDbContext db, HttpContext http, CancellationToken ct)
    {
        var organization = await db.CurrentOrganization.AsNoTracking().SingleOrDefaultAsync(ct);
        if (organization is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        ETags.Set(http, organization.Version);
        return TypedResults.Ok(OrganizationResponse.From(organization));
    }

    /// <summary>
    /// Only the fields sent change. The organization row is locked first, so concurrent updates
    /// serialize and the <c>If-Match</c> check (honored when sent, <c>412</c> on a mismatch only) sees
    /// the current version. A new fallback is share-locked as an advertisement's asset is
    /// (database-schema.md §4.2), and queues its rotated renditions for every rotation in use in the
    /// same transaction (infrastructure.md §4.2); the job is enqueued after the commit.
    /// </summary>
    private static async Task<Results<Ok<OrganizationResponse>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        UpdateOrganizationRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        IBackgroundJobClient jobs,
        ILoggerFactory loggers,
        HttpContext http,
        CancellationToken ct)
    {
        var queued = 0;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            var organizationId = db.Tenant.OrganizationId;
            var organization = await db.Organizations
                .FromSql($"SELECT *, xmin FROM organization WHERE id = {organizationId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (organization is null)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);
            }

            if (!ETags.IfMatchAllows(http, organization.Version))
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status412PreconditionFailed);
            }

            var errors = new Dictionary<string, string[]>();
            Apply(request, organization, errors);

            string? baseChecksum = null;
            var fallbackChanged = request.Sent(nameof(request.FallbackAssetId)) && request.FallbackAssetId != organization.FallbackAssetId;
            if (fallbackChanged && request.FallbackAssetId is { } assetId)
            {
                baseChecksum = await ResolveFallbackAsync(db, assetId, errors, ct);
            }

            if (errors.Count > 0)
            {
                return TypedResults.ValidationProblem(errors);
            }

            if (fallbackChanged)
            {
                organization.FallbackAssetId = request.FallbackAssetId;
                if (baseChecksum is not null)
                {
                    var rotations = await RotationQueueing.RotationsInUseAsync(db, ct);
                    queued = await RotationQueueing.QueueAsync(db, baseChecksum, rotations, ct);
                }
            }

            if (db.ChangeTracker.HasChanges())
            {
                audit.Record("organization.updated", organization);
                await db.SaveChangesAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }

        if (queued > 0)
        {
            RotationScheduling.EnqueueOnce(jobs, self: null, loggers.CreateLogger(typeof(OrganizationEndpoints)));
        }

        // xmin changes with every update, so the response reads the committed row.
        var current = await db.CurrentOrganization.AsNoTracking().SingleAsync(ct);
        ETags.Set(http, current.Version);
        return TypedResults.Ok(OrganizationResponse.From(current));
    }

    /// <summary>
    /// The rotation-0 rendition checksum (bare hex) of the fallback asset, if the asset is a ready
    /// image of this organization; else null with <paramref name="errors"/> filled. A missing, deleted
    /// or foreign asset is simply not found (database-schema.md §3, step 6). The row stays
    /// share-locked until the transaction ends, so a concurrent media delete waits and then finds
    /// the fallback (§4.2).
    /// </summary>
    private static async Task<string?> ResolveFallbackAsync(
        SignoraDbContext db, Guid id, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        var organizationId = db.Tenant.OrganizationId;
        var media = await db.MediaAssets
            .FromSql($"""
                SELECT *, xmin FROM media_asset
                WHERE id = {id} AND organization_id = {organizationId} AND deleted_at IS NULL
                FOR SHARE
                """)
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        if (media is null)
        {
            errors["fallbackAssetId"] = ["No such media asset."];
            return null;
        }

        if (media.Kind != MediaKind.Image)
        {
            errors["fallbackAssetId"] = ["The fallback must be an image."];
            return null;
        }

        if (media.Status != MediaAssetStatus.Ready)
        {
            errors["fallbackAssetId"] = ["The media is not ready."];
            return null;
        }

        var checksum = await db.MediaRenditions.AsNoTracking()
            .Where(r => r.MediaAssetId == id && r.Profile == RenditionProfile.Image_1080p)
            .Select(r => r.ChecksumSha256)
            .SingleOrDefaultAsync(ct);
        if (checksum is null)
        {
            errors["fallbackAssetId"] = ["The media is not ready."];
        }

        return checksum;
    }

    /// <summary>Validates and applies the name, fit and color (database-schema.md §2.1 checks). The name is trimmed; the color is stored in lowercase.</summary>
    private static void Apply(UpdateOrganizationRequest request, Organization organization, Dictionary<string, string[]> errors)
    {
        if (request.Sent(nameof(request.Name)))
        {
            // Characters as PostgreSQL's length() counts them: code points, not UTF-16 units.
            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.EnumerateRunes().Count() > 200)
            {
                errors["name"] = ["Required, at most 200 characters."];
            }
            else if (name.Any(char.IsControl))
            {
                errors["name"] = ["No control characters."];
            }
            else
            {
                organization.Name = name;
            }
        }

        if (request.Sent(nameof(request.DefaultFit)))
        {
            if (request.DefaultFit is not { } fit)
            {
                errors["defaultFit"] = ["Required."];
            }
            else
            {
                organization.DefaultFit = fit;
            }
        }

        if (request.Sent(nameof(request.DefaultBackgroundColor)))
        {
            if (request.DefaultBackgroundColor is not { } color || !HexColor().IsMatch(color))
            {
                errors["defaultBackgroundColor"] = ["A color as #rrggbb."];
            }
            else
            {
                organization.DefaultBackgroundColor = color.ToLowerInvariant();
            }
        }
    }

    // \z, not $: $ also matches before a final line break.
    [GeneratedRegex(@"^#[0-9a-fA-F]{6}\z")]
    private static partial Regex HexColor();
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

/// <summary>
/// <c>PATCH /api/v1/organization</c>: only the fields sent change, and <c>null</c> clears the fallback.
/// The setters record which fields the body had.
/// </summary>
internal sealed class UpdateOrganizationRequest
{
    private readonly HashSet<string> _sent = [];

    public string? Name { get; set { field = value; _sent.Add(nameof(Name)); } }
    public Fit? DefaultFit { get; set { field = value; _sent.Add(nameof(DefaultFit)); } }
    public string? DefaultBackgroundColor { get; set { field = value; _sent.Add(nameof(DefaultBackgroundColor)); } }
    public Guid? FallbackAssetId { get; set { field = value; _sent.Add(nameof(FallbackAssetId)); } }

    public bool Sent(string property) => _sent.Contains(property);
}
