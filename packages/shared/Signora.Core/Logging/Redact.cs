using System.Security.Cryptography;
using System.Text;

namespace Signora.Core.Logging;

/// <summary>
/// Masks values that must never appear in logs: tokens, pairing codes and presigned URLs
/// (technical-blueprint §6). Use it whenever one of these goes into a log message or scope.
/// </summary>
public static class Redact
{
    /// <summary>
    /// A token becomes the first 8 hex characters of the SHA-256 of its string, as sent in the
    /// <c>Authorization</c> header (<c>sha256:1a2b3c4d</c>). Access tokens are stored hashed the
    /// same way (sync-protocol.md §3), so the fingerprint matches the start of the stored hash.
    /// </summary>
    public static string Token(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return string.Empty;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return "sha256:" + Convert.ToHexStringLower(hash)[..8];
    }

    /// <summary>
    /// A pairing code keeps its first two characters and its separators: <c>AB12-CD34</c> becomes
    /// <c>AB**-****</c>. Codes shorter than six characters are masked completely.
    /// </summary>
    public static string Code(string? code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return string.Empty;
        }

        var keep = code.Count(char.IsLetterOrDigit) >= 6 ? 2 : 0;
        var masked = new StringBuilder(code.Length);
        foreach (var c in code)
        {
            if (!char.IsLetterOrDigit(c))
            {
                masked.Append(c);
            }
            else if (keep > 0)
            {
                masked.Append(c);
                keep--;
            }
            else
            {
                masked.Append('*');
            }
        }

        return masked.ToString();
    }

    /// <summary>
    /// A URL keeps scheme, host, port and path; user info is dropped, and query (where presigned
    /// signatures live) and fragment become <c>?[redacted]</c> and <c>#[redacted]</c>. Anything that
    /// is not an absolute URL is masked completely.
    /// </summary>
    public static string Url(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return string.Empty;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return "[redacted]";
        }

        var query = uri.Query.Length > 1 ? "?[redacted]" : string.Empty;
        var fragment = uri.Fragment.Length > 1 ? "#[redacted]" : string.Empty;
        // Authority is host plus any non-default port, without user info.
        return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}{query}{fragment}";
    }
}
