using System.Reflection;
using Microsoft.AspNetCore.Http.Metadata;
using Signora.Core.Storage;

namespace Signora.Api.Media;

/// <summary>
/// A 302 to a presigned GET, cacheable by the browser for 10 of its 15 minutes (api-spec.md §4.3).
/// Written by hand rather than with the framework's redirect result, which logs its destination:
/// the query string is a credential and is never logged (security.md MEDIA-2). A caller with a shorter
/// URL lifetime passes its own <c>Cache-Control</c> (the log download sends <c>no-store</c>).
/// </summary>
internal sealed class PresignedRedirect(PresignedUrl url, string cacheControl = PresignedRedirect.CacheControl) : IResult, IEndpointMetadataProvider
{
    public const string CacheControl = "private, max-age=600";

    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = StatusCodes.Status302Found;
        httpContext.Response.Headers.Location = url.Url.AbsoluteUri;
        httpContext.Response.Headers.CacheControl = cacheControl;
        return Task.CompletedTask;
    }

    public static void PopulateMetadata(MethodInfo method, EndpointBuilder builder) =>
        builder.Metadata.Add(new ProducesResponseTypeMetadata(StatusCodes.Status302Found, typeof(void)));
}
