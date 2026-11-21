namespace Signora.Api.Hosting;

/// <summary>Row-version ETags of single-resource GETs and <c>If-Match</c> on updates (api-spec.md §2).</summary>
internal static class ETags
{
    public static void Set(HttpContext http, uint version) => http.Response.Headers.ETag = $"\"{version}\"";

    /// <summary>True without <c>If-Match</c>, or when it names <paramref name="version"/>.</summary>
    public static bool IfMatchAllows(HttpContext http, uint version)
    {
        var ifMatch = http.Request.Headers.IfMatch.ToString();
        return ifMatch.Length == 0 || Matches(ifMatch, version);
    }

    /// <summary>
    /// <c>*</c>, or one of the listed entity tags. A <c>W/</c> prefix is ignored: Cloudflare weakens
    /// the ETag when it compresses a response, and the tag still names this row version.
    /// </summary>
    private static bool Matches(string ifMatch, uint version) =>
        ifMatch.Split(',', StringSplitOptions.TrimEntries).Any(tag =>
            tag == "*" || (tag.StartsWith("W/", StringComparison.Ordinal) ? tag[2..] : tag) == $"\"{version}\"");
}
