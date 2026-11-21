namespace Signora.Api.Hosting;

/// <summary>Patterns for <c>ILIKE</c> with <c>\</c> as the escape character.</summary>
internal static class LikePattern
{
    /// <summary>Escapes <c>\</c>, <c>%</c> and <c>_</c>, so <paramref name="value"/> matches literally.</summary>
    public static string Escape(string value) =>
        value.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
}
