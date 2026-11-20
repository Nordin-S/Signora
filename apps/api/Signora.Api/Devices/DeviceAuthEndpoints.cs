using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Api.Auth;
using Signora.Api.Hosting;
using Signora.Core.Audit;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Logging;
using Signora.Core.Tenancy;

namespace Signora.Api.Devices;

/// <summary>
/// The anonymous device endpoints (api-spec.md §8.1, sync-protocol.md §3): start pairing, get a
/// challenge, exchange a signed challenge for an access token.
/// </summary>
internal static partial class DeviceAuthEndpoints
{
    /// <summary>15 minutes (sync-protocol.md §3.2).</summary>
    public static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(15);

    /// <summary>60 seconds (sync-protocol.md §3.3).</summary>
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromSeconds(60);

    public const int PollIntervalSeconds = 5;

    /// <summary>Crockford base32: <c>0-9 A-Z</c> without <c>I L O U</c>.</summary>
    private const string CodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private const int CodeLength = 8;

    /// <summary>A code collides with an open one about once in 2⁴⁰/open pairings; a few retries are plenty.</summary>
    private const int CodeAttempts = 5;

    private const string OpenCodeIndex = "device_pairing_open_code_key";

    public static RouteGroupBuilder MapDeviceAuthEndpoints(this RouteGroupBuilder device)
    {
        // Anonymous: a bearer token on these requests is ignored, never authenticated (DeviceTokenAuth).
        device.MapPost("/pairing", PairAsync)
            .AllowAnonymous()
            .RequireRateLimiting(DeviceRateLimits.Pairing)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        device.MapPost("/token/challenge", ChallengeAsync)
            .AllowAnonymous()
            .RequireRateLimiting(DeviceRateLimits.TokenExchange)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        device.MapPost("/token", TokenAsync)
            .AllowAnonymous()
            .RequireRateLimiting(DeviceRateLimits.TokenExchange)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status410Gone)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        return device;
    }

    /// <summary>
    /// <c>POST /device/v1/pairing</c>: a new code for this key. A key with an active credential gets
    /// <c>409 device_has_credential</c>. A revoked key is paired as usual and learns its state from a
    /// signed <c>/token</c> (security.md PAIR-8): this endpoint is unauthenticated and reveals nothing.
    /// </summary>
    private static async Task<Results<Created<PairingResponse>, ValidationProblem, ProblemHttpResult>> PairAsync(
        PairingRequest request,
        SignoraDbContext db,
        DeviceAuthLookup lookup,
        AuthSettings settings,
        TimeProvider time,
        HttpContext http,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var publicKey = DecodeBase64Url(request.PublicKey, DeviceKeys.PublicKeyLength);
        if (publicKey is null || !DeviceKeys.IsValidPublicKey(publicKey))
        {
            errors["publicKey"] = ["A base64url raw Ed25519 public key: 32 bytes, a canonical point of full order."];
        }

        request.DeviceInfo?.Validate(errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var fingerprint = DeviceKeys.Fingerprint(publicKey!);
        var credential = await lookup.FindCredentialAsync(fingerprint, ct);
        if (credential?.Status == CredentialStatus.Active)
        {
            return Problem(StatusCodes.Status409Conflict, "device_has_credential", "This key is already bound to a device: call /device/v1/token.");
        }

        var expiresAt = time.GetUtcNow() + PairingLifetime;
        var deviceInfo = request.DeviceInfo?.ToStoredJson() ?? "{}";
        var requesterIp = HttpAuditActorSource.ClientIp(http);
        for (var attempt = 1; ; attempt++)
        {
            var pairing = new DevicePairing
            {
                Code = RandomNumberGenerator.GetString(CodeAlphabet, CodeLength),
                PublicKey = publicKey!,
                KeyFingerprint = fingerprint,
                DeviceInfo = deviceInfo,
                RequesterIp = requesterIp,
                ExpiresAt = expiresAt,
            };
            db.DevicePairings.Add(pairing);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException exception) when (attempt < CodeAttempts
                && exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: OpenCodeIndex })
            {
                db.Entry(pairing).State = EntityState.Detached;
                continue;
            }

            LogPairingStarted(loggers.CreateLogger(typeof(DeviceAuthEndpoints)), pairing.Id, Redact.Code(pairing.Code), fingerprint);
            return TypedResults.Created((string?)null, new PairingResponse(
                pairing.Id,
                pairing.Code,
                $"{pairing.Code[..4]}-{pairing.Code[4..]}",
                expiresAt,
                PollIntervalSeconds,
                // The code travels in the fragment, which never reaches a server (D24).
                $"{settings.PublicAppUrl}/devices/claim#code={pairing.Code}"));
        }
    }

    /// <summary><c>POST /device/v1/token/challenge</c>: a single-use nonce, valid 60 seconds.</summary>
    private static async Task<Created<ChallengeResponse>> ChallengeAsync(SignoraDbContext db, TimeProvider time, CancellationToken ct)
    {
        var challenge = new DeviceAuthChallenge
        {
            Nonce = RandomNumberGenerator.GetBytes(32),
            ExpiresAt = time.GetUtcNow() + ChallengeLifetime,
        };
        db.DeviceAuthChallenges.Add(challenge);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created(
            (string?)null,
            new ChallengeResponse(challenge.Id, Base64Url.EncodeToString(challenge.Nonce), challenge.ExpiresAt));
    }

    /// <summary>
    /// <c>POST /device/v1/token</c>: consumes the challenge, then verifies the signature against the
    /// key on the credential or the latest pairing. Only then does it charge the key's rate limit and
    /// answer with the key's state (security.md TOK-4): an access token, <c>409 pairing_pending</c>,
    /// <c>410 pairing_expired</c> or <c>403 device_revoked</c>.
    /// </summary>
    private static async Task<Results<Ok<TokenResponse>, ValidationProblem, ProblemHttpResult>> TokenAsync(
        TokenRequest request,
        SignoraDbContext db,
        DeviceAuthLookup lookup,
        TenantContext tenant,
        KeyFingerprintLimiter limiter,
        TimeProvider time,
        HttpContext http,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.ChallengeId == Guid.Empty)
        {
            errors["challengeId"] = ["Required."];
        }

        if (request.KeyFingerprint is null || !Fingerprint().IsMatch(request.KeyFingerprint))
        {
            errors["keyFingerprint"] = ["64 lowercase hex characters: sha256 of the raw public key."];
        }

        var signature = DecodeBase64Url(request.Signature, DeviceKeys.SignatureLength);
        if (signature is null)
        {
            errors["signature"] = ["A base64url 64-byte Ed25519 signature."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var challengeId = request.ChallengeId;
        var fingerprint = request.KeyFingerprint!;

        // Consumed before anything else, so a challenge is used once whatever the outcome (TOK-1).
        // The nonce is read first: once consumed, PruneAuthArtifacts may delete the row at any time.
        var now = time.GetUtcNow();
        var nonce = await db.DeviceAuthChallenges.AsNoTracking()
            .Where(c => c.Id == challengeId && c.ConsumedAt == null && c.ExpiresAt > now)
            .Select(c => c.Nonce)
            .SingleOrDefaultAsync(ct);
        if (nonce is null || !await db.DeviceAuthChallenges.TryConsumeAsync(challengeId, now, ct))
        {
            return ChallengeInvalid();
        }

        var credential = await lookup.FindCredentialAsync(fingerprint, ct);
        var pairing = credential is null
            ? await db.DevicePairings.AsNoTracking()
                .Where(p => p.KeyFingerprint == fingerprint)
                .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
                .FirstOrDefaultAsync(ct)
            : null;
        var publicKey = credential?.PublicKey ?? pairing?.PublicKey;
        if (publicKey is null)
        {
            return Problem(StatusCodes.Status401Unauthorized, "unknown_key", "No pairing or credential has this key.");
        }

        var message = DeviceKeys.TokenMessage(challengeId, Base64Url.EncodeToString(nonce), fingerprint);
        if (!DeviceKeys.Verify(publicKey, signature!, message))
        {
            return ChallengeInvalid();
        }

        // Charged only once the signature verifies: the fingerprint is no secret, so counting
        // failed attempts would let anyone lock a device out. Those count against the IP limit.
        using (var lease = limiter.Acquire(fingerprint))
        {
            if (!lease.IsAcquired)
            {
                DeviceRateLimits.SetRetryAfter(http.Response, lease);
                return Problem(StatusCodes.Status429TooManyRequests, "rate_limited", null);
            }
        }

        var logger = loggers.CreateLogger(typeof(DeviceAuthEndpoints));
        if (credential is null)
        {
            return pairing!.ClaimedAt is null && pairing.ExpiresAt > now
                ? Problem(
                    StatusCodes.Status409Conflict,
                    "pairing_pending",
                    "The code is on screen and not claimed yet.",
                    ("pairingExpiresAt", pairing.ExpiresAt))
                : Problem(StatusCodes.Status410Gone, "pairing_expired", "Start a new pairing with the same key.");
        }

        // The key is the device's: from here on the request acts for its organization.
        tenant.Set(credential.OrganizationId);
        if (credential.Status == CredentialStatus.Revoked)
        {
            // Once per credential per hour, so a revoked key cannot flood the audit log (TOK-8).
            await AuditWindows.RecordOnceAsync(
                http,
                "device.token_denied",
                credential.Id.ToString(),
                audit => audit.Record("device.token_denied", "device", credential.DeviceId, new Dictionary<string, object?> { ["credentialId"] = credential.Id }),
                ct);

            LogRevokedKey(logger, credential.DeviceId, credential.Id);
            return Problem(StatusCodes.Status403Forbidden, "device_revoked", "This device's key is revoked.");
        }

        var (token, hash) = DeviceTokenAuth.NewToken();
        db.DeviceAccessTokens.Add(new DeviceAccessToken
        {
            TokenHash = hash,
            DeviceId = credential.DeviceId,
            CredentialId = credential.Id,
            ExpiresAt = now + DeviceTokenAuth.Lifetime,
        });
        credential.LastUsedAt = now;
        await db.SaveChangesAsync(ct);

        LogTokenIssued(logger, credential.DeviceId, Redact.Token(token));
        return TypedResults.Ok(new TokenResponse(token, (int)DeviceTokenAuth.Lifetime.TotalSeconds, credential.DeviceId, credential.OrganizationId));
    }

    private static ProblemHttpResult ChallengeInvalid() => Problem(
        StatusCodes.Status401Unauthorized,
        "challenge_invalid",
        "The challenge is unknown, expired or used, or the signature does not verify.");

    private static ProblemHttpResult Problem(int status, string code, string? detail, params (string Key, object? Value)[] extra)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code };
        foreach (var (key, value) in extra)
        {
            extensions[key] = value;
        }

        return TypedResults.Problem(statusCode: status, detail: detail, extensions: extensions);
    }

    /// <summary>
    /// Exactly <paramref name="length"/> bytes of base64url (padding optional), or null.
    /// </summary>
    private static byte[]? DecodeBase64Url(string? value, int length)
    {
        // TryDecodeFromChars throws on characters outside the alphabet; IsValid checks them first.
        if (value is null || !Base64Url.IsValid(value, out var decodedLength) || decodedLength != length)
        {
            return null;
        }

        var buffer = new byte[length];
        return Base64Url.TryDecodeFromChars(value, buffer, out var written) && written == length ? buffer : null;
    }

    [GeneratedRegex(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Fingerprint();

    [LoggerMessage(LogLevel.Information, "Pairing {PairingId} started with code {Code} for key {KeyFingerprint}")]
    private static partial void LogPairingStarted(ILogger logger, Guid pairingId, string code, string keyFingerprint);

    [LoggerMessage(LogLevel.Debug, "Access token {Token} issued to device {DeviceId}")]
    private static partial void LogTokenIssued(ILogger logger, Guid deviceId, string token);

    [LoggerMessage(LogLevel.Warning, "Revoked key of device {DeviceId} asked for a token (credential {CredentialId})")]
    private static partial void LogRevokedKey(ILogger logger, Guid deviceId, Guid credentialId);
}

internal sealed class PairingRequest
{
    public required string PublicKey { get; init; }

    /// <summary>Optional, and every field in it.</summary>
    public DeviceInfo? DeviceInfo { get; init; }
}

internal sealed record PairingResponse(
    Guid PairingId,
    string Code,
    string DisplayCode,
    DateTimeOffset ExpiresAt,
    int PollIntervalSeconds,
    string ClaimUrl);

internal sealed record ChallengeResponse(Guid ChallengeId, string Nonce, DateTimeOffset ExpiresAt);

internal sealed record TokenRequest(Guid ChallengeId, string KeyFingerprint, string Signature);

internal sealed record TokenResponse(string AccessToken, int ExpiresInSeconds, Guid DeviceId, Guid OrganizationId);
