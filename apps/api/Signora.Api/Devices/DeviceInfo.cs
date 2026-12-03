using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Signora.Api.Devices;

/// <summary>
/// What an unclaimed device says about itself at pairing (api-spec.md §8.1). Unauthenticated and
/// later shown to Admins, so it is bounded: only these fields (others are dropped while reading),
/// short strings without control characters, and at most <see cref="MaxStoredBytes"/> stored
/// (security.md PAIR-9). The dashboard renders it as text.
/// </summary>
internal sealed partial class DeviceInfo
{
    // The attributes document the limits in the contract; Validate enforces them.
    [MaxLength(MaxTextLength)]
    public string? Model { get; init; }

    [MaxLength(MaxSerialLength)]
    public string? Serial { get; init; }

    [MaxLength(MaxMacs)]
    public IReadOnlyList<string>? Macs { get; init; }

    [MaxLength(MaxTextLength)]
    public string? PlayerVersion { get; init; }

    [MaxLength(MaxTextLength)]
    public string? Hostname { get; init; }

    public const int MaxTextLength = 100;
    public const int MaxSerialLength = 64;
    public const int MaxMacs = 8;
    public const int MaxStoredBytes = 4096;

    /// <summary>As stored in <c>device_pairing.device_info</c>: camelCase, fields the device left out omitted.</summary>
    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToStoredJson() => JsonSerializer.Serialize(this, StoredJson);

    /// <summary>Adds an entry per broken limit to <paramref name="errors"/>, keyed by the field's JSON path.</summary>
    public void Validate(Dictionary<string, string[]> errors)
    {
        Text(errors, "deviceInfo.model", Model, MaxTextLength);
        Text(errors, "deviceInfo.serial", Serial, MaxSerialLength);
        Text(errors, "deviceInfo.playerVersion", PlayerVersion, MaxTextLength);
        Text(errors, "deviceInfo.hostname", Hostname, MaxTextLength);
        if (Macs is { } macs)
        {
            if (macs.Count > MaxMacs)
            {
                errors["deviceInfo.macs"] = [$"At most {MaxMacs} entries."];
            }
            else if (macs.Any(mac => mac is null || !MacAddress().IsMatch(mac)))
            {
                errors["deviceInfo.macs"] = ["Each entry looks like aa:bb:cc:dd:ee:ff (lowercase hex)."];
            }
        }

        if (errors.Count == 0 && Encoding.UTF8.GetByteCount(ToStoredJson()) > MaxStoredBytes)
        {
            errors["deviceInfo"] = [$"At most {MaxStoredBytes} bytes."];
        }
    }

    /// <summary>A bounded plain-text field; also checks the check-in's device-supplied strings (CheckIn).</summary>
    internal static void Text(Dictionary<string, string[]> errors, string field, string? value, int maxLength)
    {
        if (value is null)
        {
            return;
        }

        // Code points, not UTF-16 units: an emoji counts once. A string that is short in units is short in runes.
        if (value.Length > maxLength && value.EnumerateRunes().Count() > maxLength)
        {
            errors[field] = [$"At most {maxLength} characters."];
        }
        else if (!IsPlainText(value))
        {
            errors[field] = ["Control and format characters (bidi overrides, zero-width) and lone surrogates are not allowed."];
        }
    }

    /// <summary>
    /// No control or format characters (bidi overrides and zero-width characters can disguise text
    /// in the dashboard) and no lone surrogates.
    /// </summary>
    private static bool IsPlainText(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsSurrogate(value[i]) && !char.IsSurrogatePair(value, i))
            {
                return false;
            }

            var category = CharUnicodeInfo.GetUnicodeCategory(value, i);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                return false;
            }

            if (char.IsHighSurrogate(value[i]))
            {
                i++;
            }
        }

        return true;
    }

    [GeneratedRegex(@"^[0-9a-f]{2}(:[0-9a-f]{2}){5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex MacAddress();
}
