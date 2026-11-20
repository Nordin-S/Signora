using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Signora.Api.Devices;

/// <summary>
/// Device key checks (api-spec.md §8.1, security.md TOK-2, TOK-3), through BouncyCastle's RFC 8032
/// Ed25519, never a hand-written verifier.
/// </summary>
internal static class DeviceKeys
{
    public const int PublicKeyLength = 32;
    public const int SignatureLength = 64;

    /// <summary>Domain separation: the device key signs nothing else in this form (TOK-2).</summary>
    public const string SignedMessagePrefix = "signora-device-token-v1";

    /// <summary>
    /// True when the 32 bytes are the canonical encoding of a point on the curve with full (prime)
    /// order. The all-zero key, the other low-order points and non-canonical encodings fail.
    /// </summary>
    public static bool IsValidPublicKey(ReadOnlySpan<byte> publicKey) =>
        publicKey.Length == PublicKeyLength && Ed25519.ValidatePublicKeyFull(publicKey);

    /// <summary>Lowercase hex of sha256(raw public key) (sync-protocol.md §3.1).</summary>
    public static string Fingerprint(ReadOnlySpan<byte> publicKey) => Convert.ToHexStringLower(SHA256.HashData(publicKey));

    /// <summary>
    /// The token exchange's signed message (sync-protocol.md §3.3), UTF-8. <paramref name="nonce"/> is the
    /// base64url string the challenge response carried.
    /// </summary>
    public static byte[] TokenMessage(Guid challengeId, string nonce, string keyFingerprint) =>
        Encoding.UTF8.GetBytes($"{SignedMessagePrefix}\n{challengeId}\n{nonce}\n{keyFingerprint}");

    /// <summary>
    /// Strict verification: the key must pass <see cref="IsValidPublicKey"/>; the library rejects a
    /// non-canonical <c>S</c> (not below the group order) and non-canonical point encodings.
    /// </summary>
    public static bool Verify(byte[] publicKey, byte[] signature, byte[] message) =>
        signature.Length == SignatureLength
        && IsValidPublicKey(publicKey)
        && Ed25519.Verify(signature, 0, publicKey, 0, message, 0, message.Length);
}
