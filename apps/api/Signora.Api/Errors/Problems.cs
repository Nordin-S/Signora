using System.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;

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

    public static void Customize(ProblemDetailsContext context)
    {
        var problem = context.ProblemDetails;
        var status = problem.Status ?? context.HttpContext.Response.StatusCode;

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
