using System.Buffers.Text;
using System.Text.Json;

namespace Signora.Api.Hosting;

/// <summary>
/// The opaque cursor of a list sorted by name, then id (api-spec.md §2): the last item's sort key,
/// <c>(name, id)</c>, as base64url JSON.
/// </summary>
internal sealed record NameCursor(string Name, Guid Id)
{
    public string Encode() => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(this));

    public static NameCursor? Parse(string cursor)
    {
        try
        {
            return JsonSerializer.Deserialize<NameCursor>(Base64Url.DecodeFromChars(cursor)) is { Name: not null } parsed && !parsed.Name.Any(char.IsControl)
                ? parsed
                : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }
}
