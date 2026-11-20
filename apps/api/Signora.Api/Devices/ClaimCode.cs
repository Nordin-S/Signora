namespace Signora.Api.Devices;

/// <summary>
/// Reads a pairing code as an admin types it (api-spec.md §4.2): case, dashes and whitespace are
/// ignored, and Crockford decoding maps O to 0 and I and L to 1.
/// </summary>
internal static class ClaimCode
{
    public const int Length = 8;

    /// <summary>The stored form (8 symbols of <c>0-9 A-H J K M N P-T V-Z</c>), or null if it cannot be one.</summary>
    public static string? Normalize(string input)
    {
        Span<char> code = stackalloc char[Length];
        var length = 0;
        foreach (var ch in input)
        {
            if (ch == '-' || char.IsWhiteSpace(ch))
            {
                continue;
            }

            var symbol = char.ToUpperInvariant(ch) switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                var c => c,
            };
            if (!IsSymbol(symbol) || length == Length)
            {
                return null;
            }

            code[length++] = symbol;
        }

        return length == Length ? new string(code) : null;
    }

    private static bool IsSymbol(char c) => char.IsAsciiDigit(c) || (char.IsAsciiLetterUpper(c) && c is not ('I' or 'L' or 'O' or 'U'));
}
