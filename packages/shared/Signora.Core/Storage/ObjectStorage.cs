using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Web;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using Amazon.Util;

namespace Signora.Core.Storage;

/// <summary>
/// The one object storage client the API and the worker share: the S3 API against Cloudflare R2
/// in production and Garage in development and self-hosting (infrastructure.md §6, §6.1; D25).
/// Object keys follow the layout in infrastructure.md §6. Presigned URLs are credentials
/// (security.md MEDIA-2): nothing here logs them, and <see cref="PresignedUrl"/> redacts itself.
/// </summary>
public sealed class ObjectStorage : IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;
    private readonly Protocol _protocol;

    internal ObjectStorage(StorageSettings settings)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = settings.ServiceUrl.AbsoluteUri,
            // R2 and Garage (s3_region = "auto") both sign with region "auto".
            AuthenticationRegion = "auto",
            ForcePathStyle = settings.ForcePathStyle,
            // AWSSDK.S3 4.x adds CRC checksums to every request and validates them on responses
            // by default; R2 and Garage do not take all of them. Only where the operation requires one.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        _client = new AmazonS3Client(new BasicAWSCredentials(settings.AccessKeyId, settings.SecretAccessKey), config);
        _bucket = settings.Bucket;
        _protocol = settings.ServiceUrl.Scheme == Uri.UriSchemeHttp ? Protocol.HTTP : Protocol.HTTPS;
    }

    /// <summary>
    /// A presigned PUT for a browser upload (api-spec.md §4.3). <paramref name="contentType"/> is
    /// signed, so the client must send exactly that <c>Content-Type</c>.
    /// </summary>
    public Task<PresignedUrl> PresignPutAsync(string key, string contentType, TimeSpan lifetime) =>
        PresignAsync(new GetPreSignedUrlRequest { Key = key, Verb = HttpVerb.PUT, ContentType = contentType }, lifetime);

    /// <summary>A presigned GET for a device or a dashboard preview (blueprint principle 2).</summary>
    public Task<PresignedUrl> PresignGetAsync(string key, TimeSpan lifetime) =>
        PresignAsync(new GetPreSignedUrlRequest { Key = key, Verb = HttpVerb.GET }, lifetime);

    /// <summary>
    /// The object's size in bytes (HEAD), or null when it does not exist. A HEAD 404 has no body,
    /// so a missing bucket looks the same: that case is checked and throws, rather than passing
    /// for a missing object.
    /// </summary>
    public async Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var response = await Reachable(() => _client.GetObjectMetadataAsync(
                new GetObjectMetadataRequest { BucketName = _bucket, Key = key }, cancellationToken), cancellationToken);
            return response.ContentLength;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            if (!await Reachable(() => AmazonS3Util.DoesS3BucketExistV2Async(_client, _bucket), cancellationToken))
            {
                throw new InvalidOperationException($"Bucket {_bucket} does not exist.", e);
            }

            return null;
        }
    }

    /// <summary>Streams a local file to <paramref name="key"/>, replacing any object there.</summary>
    public async Task UploadAsync(string key, string filePath, string contentType, CancellationToken cancellationToken)
    {
        await Reachable(() => _client.PutObjectAsync(PutRequest(key, contentType, filePath: filePath), cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Uploads <paramref name="content"/> (seekable, read from its current position to its end) to
    /// <paramref name="key"/>, replacing any object there. The caller disposes the stream.
    /// </summary>
    public async Task UploadAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        await Reachable(() => _client.PutObjectAsync(PutRequest(key, contentType, content: content), cancellationToken), cancellationToken);
    }

    private PutObjectRequest PutRequest(string key, string contentType, string? filePath = null, Stream? content = null) =>
        new()
        {
            BucketName = _bucket,
            Key = key,
            FilePath = filePath,
            InputStream = content,
            // The stream is the caller's: it stays open for it to dispose.
            AutoCloseStream = false,
            ContentType = contentType,
            // R2 does not support the streaming SigV4 payload signature, so over HTTPS the body
            // is sent unsigned and TLS protects it. The SDK refuses that over plain HTTP (the dev
            // Garage), where it signs the payload in chunks, which Garage supports.
            DisablePayloadSigning = _protocol == Protocol.HTTPS,
        };

    /// <summary>
    /// Downloads <paramref name="key"/> to a local file, replacing it. The bytes go to a temporary
    /// sibling first, renamed over <paramref name="filePath"/> only once complete, so a failed
    /// download never leaves a partial file under the final name.
    /// </summary>
    public async Task DownloadAsync(string key, string filePath, CancellationToken cancellationToken)
    {
        var partial = $"{filePath}.{Guid.CreateVersion7():N}.part";
        try
        {
            await Reachable(async () =>
            {
                using var response = await _client.GetObjectAsync(
                    new GetObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
                await response.WriteResponseStreamToFileAsync(partial, append: false, cancellationToken);
                return 0;
            }, cancellationToken);

            File.Move(partial, filePath, overwrite: true);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    /// <summary>Deletes <paramref name="key"/>. Deleting a missing object succeeds.</summary>
    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await Reachable(() => _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, cancellationToken), cancellationToken);
    }

    public void Dispose() => _client.Dispose();

    /// <summary>
    /// The SDK lets a refused or reset connection escape as a raw <see cref="HttpRequestException"/>
    /// (or an <see cref="IOException"/> over a <see cref="SocketException"/>), and a timeout as a
    /// <see cref="OperationCanceledException"/> the caller did not ask for. Those reach callers as an
    /// <see cref="AmazonClientException"/> with the original as inner exception, so the API can tell a
    /// failing store from its own errors (<see cref="IsTransientFailure"/>).
    /// </summary>
    private static async Task<T> Reachable<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        try
        {
            return await operation();
        }
        catch (Exception e) when (e is HttpRequestException or SocketException
            || (e is IOException && Chain(e).Any(x => x is SocketException))
            || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new AmazonClientException("The object store could not be reached.", e);
        }
    }

    private static IEnumerable<Exception> Chain(Exception e)
    {
        for (var current = e; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }

    /// <summary>
    /// A failure worth retrying: a connection or HTTP failure, an SDK timeout (not the caller's
    /// cancellation), or an S3 answer of 5xx or 429. A 4xx (403 AccessDenied, NoSuchBucket) and a
    /// local error are not. The inner exceptions are searched, so what <c>Reachable</c> wrapped counts.
    /// </summary>
    public static bool IsTransientFailure(Exception e, CancellationToken cancellationToken)
    {
        foreach (var current in Chain(e))
        {
            switch (current)
            {
                case AmazonServiceException s:
                    return s.StatusCode is 0 or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;
                case HttpRequestException or SocketException:
                    return true;
                case OperationCanceledException:
                    // An SDK or socket timeout, not our cancellation.
                    return !cancellationToken.IsCancellationRequested;
            }
        }

        return false;
    }

    /// <remarks>
    /// The SDK counts <c>X-Amz-Expires</c> from its per-endpoint clock, which it corrects by the
    /// skew it learns from the store's <c>Date</c> headers. Those have whole seconds, so that clock
    /// can be a second or so behind <see cref="AWSSDKUtils.CorrectedUtcNow"/>, and the signed
    /// lifetime longer than asked (#100). An overshoot is therefore signed again, shortened by the
    /// excess, so the signed lifetime never exceeds <paramref name="lifetime"/> (blueprint principle
    /// 2). A lifetime that comes out short is kept: lengthening it would only move the overshoot
    /// into <see cref="PresignedUrl.ExpiresAt"/>, which is read back from what was signed:
    /// <c>X-Amz-Date</c> plus <c>X-Amz-Expires</c>.
    /// </remarks>
    private async Task<PresignedUrl> PresignAsync(GetPreSignedUrlRequest request, TimeSpan lifetime)
    {
        request.BucketName = _bucket;
        request.Protocol = _protocol;
        // X-Amz-Date has whole seconds, and the SDK rounds the difference: start from a whole second
        // and sign a whole number of seconds.
        var wanted = (long)Math.Floor(lifetime.TotalSeconds);
        var now = AWSSDKUtils.CorrectedUtcNow;
        request.Expires = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)).AddSeconds(wanted);
        for (var attempt = 1; ; attempt++)
        {
            var url = new Uri(await _client.GetPreSignedURLAsync(request));
            var excess = SignedSeconds(url) - wanted;
            if (excess <= 0)
            {
                return new PresignedUrl(url, SignedExpiry(url));
            }

            // Two corrections settle any skew that holds still; one that keeps moving is a fault.
            if (attempt == 3)
            {
                throw new InvalidOperationException($"The presigned URL kept coming out longer than {wanted} s.");
            }

            request.Expires = request.Expires.Value.AddSeconds(-excess);
        }
    }

    private static long SignedSeconds(Uri url) => long.Parse(
        HttpUtility.ParseQueryString(url.Query)["X-Amz-Expires"]
            ?? throw new InvalidOperationException("The presigned URL has no X-Amz-Expires."),
        CultureInfo.InvariantCulture);

    internal static DateTimeOffset SignedExpiry(Uri url)
    {
        var signedAt = DateTimeOffset.ParseExact(
            HttpUtility.ParseQueryString(url.Query)["X-Amz-Date"]
                ?? throw new InvalidOperationException("The presigned URL has no X-Amz-Date."),
            "yyyyMMdd'T'HHmmss'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return signedAt.AddSeconds(SignedSeconds(url));
    }
}
