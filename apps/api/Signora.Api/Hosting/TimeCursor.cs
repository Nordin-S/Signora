using System.Buffers.Text;
using System.Text.Json;

namespace Signora.Api.Hosting;

/// <summary>
/// The opaque cursor of a list sorted newest first (api-spec.md §2): the last item's
/// <c>(created_at, id)</c> as base64url JSON. The time is in ticks, so it round-trips what PostgreSQL
/// stores (microseconds) exactly; the id breaks ties between rows made in the same instant.
/// </summary>
internal sealed record TimeCursor(long Ticks, Guid Id)
{
    public DateTimeOffset At => new(Ticks, TimeSpan.Zero);

    public static TimeCursor For(DateTimeOffset createdAt, Guid id) => new(createdAt.UtcTicks, id);

    public string Encode() => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(this));

    public static TimeCursor? Parse(string cursor)
    {
        try
        {
            return JsonSerializer.Deserialize<TimeCursor>(Base64Url.DecodeFromChars(cursor)) is { } parsed
                && parsed.Id != Guid.Empty
                && parsed.Ticks >= 0 && parsed.Ticks <= DateTime.MaxValue.Ticks
                ? parsed
                : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }
}
