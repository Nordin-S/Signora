using Signora.Core.Logging;

namespace Signora.Core.Storage;

/// <summary>
/// A presigned URL and when it stops working. Its query string is the credential (security.md
/// MEDIA-2), so <see cref="ToString"/> redacts it: logging the object never leaks the signature.
/// Hand <see cref="Url"/> to the client; never store or log it.
/// </summary>
public sealed record PresignedUrl(Uri Url, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"{Redact.Url(Url.AbsoluteUri)} (expires {ExpiresAt:O})";
}
