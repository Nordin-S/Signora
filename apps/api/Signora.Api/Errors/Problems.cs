using System.Diagnostics;
using Amazon.Runtime;
using Microsoft.AspNetCore.Http.HttpResults;
using Signora.Api.Hosting;
using Signora.Core.Deployments;
using Signora.Core.Storage;

namespace Signora.Api.Errors;

/// <summary>
/// Gives every problem details response (RFC 9457) the stable <c>code</c>, matching <c>type</c>
/// and <c>traceId</c> from api-spec §5. Endpoints set a specific code in <c>Extensions["code"]</c>;
/// otherwise the status picks a generic one.
/// </summary>
internal static class Problems
{
    public const string TypeBase = "https://signora.dev/errors/";

    private static readonly Dictionary<int, string> GenericCodes = new()
    {
        [StatusCodes.Status400BadRequest] = "validation_failed",
        [StatusCodes.Status401Unauthorized] = "unauthenticated",
        [StatusCodes.Status403Forbidden] = "forbidden",
        [StatusCodes.Status404NotFound] = "not_found",
        [StatusCodes.Status405MethodNotAllowed] = "method_not_allowed",
        [StatusCodes.Status412PreconditionFailed] = "precondition_failed",
        [StatusCodes.Status413PayloadTooLarge] = "payload_too_large",
        [StatusCodes.Status415UnsupportedMediaType] = "unsupported_media_type",
        [StatusCodes.Status428PreconditionRequired] = "precondition_required",
        [StatusCodes.Status429TooManyRequests] = "rate_limited",
        [StatusCodes.Status500InternalServerError] = "internal_error",
        [StatusCodes.Status503ServiceUnavailable] = "unavailable",
    };

    /// <summary>
    /// <c>409 in_use</c> (database-schema.md §4.2): <paramref name="detail"/> and <c>references</c>,
    /// each <c>{ type, id }</c> of what still uses the resource.
    /// </summary>
    public static ProblemHttpResult InUse(string detail, string referenceType, IEnumerable<Guid> referenceIds) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            detail: detail,
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "in_use",
                ["references"] = referenceIds.Select(id => new { type = referenceType, id }).ToList(),
            });

    /// <summary><c>409 deploy_blocked</c> (api-spec.md §4.6): <c>blocking</c> lists what stops the deploy.</summary>
    public static ProblemHttpResult DeployBlocked(IReadOnlyList<DeployBlocker> blocking) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            detail: "The campaign cannot be deployed as it is.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "deploy_blocked",
                ["blocking"] = blocking,
            });

    /// <summary>
    /// <c>409 media_purged</c> (api-spec.md §4.6): a file the deployment names is no longer stored, so the
    /// snapshot cannot be assigned again (database-schema.md §4.3).
    /// </summary>
    public static ProblemHttpResult MediaPurged() =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            detail: "A file of this deployment has been purged, so it cannot be deployed again.",
            extensions: new Dictionary<string, object?> { ["code"] = "media_purged" });

    /// <summary>
    /// A transient failure of the object store: a network error, a timeout, or an S3 5xx or 429. Wrong
    /// credentials, a missing bucket and other client or configuration errors are not (500).
    /// </summary>
    public static bool IsStorageUnavailable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is AmazonServiceException or AmazonClientException)
            {
                return ObjectStorage.IsTransientFailure(exception, CancellationToken.None);
            }
        }

        return false;
    }

    public static void Customize(ProblemDetailsContext context)
    {
        var problem = context.ProblemDetails;
        var status = problem.Status ?? context.HttpContext.Response.StatusCode;

        if (context.Exception is { } failure && IsStorageUnavailable(failure))
        {
            // The object store failed or could not be reached (api-spec.md §5). Nothing of the
            // exception goes into the response; the log entry has it. Devices get no Retry-After, so
            // the agent's own backoff applies (a fixed hint would have it retry a log upload every few seconds).
            problem.Extensions["code"] = "storage_unavailable";
            problem.Detail = "The file storage is not available. Try again in a moment.";
            if (!context.HttpContext.Request.Path.StartsWithSegments(RouteGroups.DevicePrefix))
            {
                context.HttpContext.Response.Headers.RetryAfter = "5";
            }
        }

        if (!problem.Extensions.TryGetValue("code", out var value) || value is not string { Length: > 0 } code)
        {
            code = GenericCodes.GetValueOrDefault(status, "error");
            problem.Extensions["code"] = code;
        }

        problem.Type = TypeBase + code;
        // The framework sets traceId to the full traceparent (00-<trace>-<span>-01). Use the bare
        // 32-hex trace ID instead: it is what the JSON logs carry in their TraceId scope.
        problem.Extensions["traceId"] = Activity.Current?.TraceId.ToHexString() ?? context.HttpContext.TraceIdentifier;
    }
}
