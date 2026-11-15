using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Signora.Core.Data;

/// <summary>
/// Stores an enum as its lowercase name in a <c>text</c> column guarded by a <c>CHECK</c>
/// (database-schema.md §1: no PostgreSQL enum types).
/// </summary>
internal sealed class LowercaseEnumConverter<TEnum>() : ValueConverter<TEnum, string>(
    value => value.ToString().ToLowerInvariant(),
    value => Enum.Parse<TEnum>(value, true))
    where TEnum : struct, Enum;
