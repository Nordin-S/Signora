using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Signora.Core.Data;

/// <summary>
/// Stores an enum as its snake_case name (<c>InsufficientStorage</c> → <c>insufficient_storage</c>)
/// in a <c>text</c> column guarded by a <c>CHECK</c> (database-schema.md §1: no PostgreSQL enum types).
/// </summary>
internal sealed class SnakeCaseEnumConverter<TEnum>() : ValueConverter<TEnum, string>(
    value => ToText(value),
    text => FromText(text))
    where TEnum : struct, Enum
{
    private static readonly Dictionary<string, TEnum> ByText =
        Enum.GetValues<TEnum>().ToDictionary(ToText, StringComparer.Ordinal);

    public static string ToText(TEnum value) => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    public static TEnum FromText(string text) =>
        ByText.TryGetValue(text, out var value)
            ? value
            : throw new InvalidOperationException($"'{text}' is not a {typeof(TEnum).Name} value.");
}
