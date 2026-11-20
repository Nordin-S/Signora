using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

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
    private readonly TimeProvider _time;

    internal ObjectStorage(StorageSettings settings, TimeProvider time)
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
        _time = time;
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

    /// <summary>The object's size in bytes (HEAD), or null when it does not exist.</summary>
    public async Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.GetObjectMetadataAsync(
                new GetObjectMetadataRequest { BucketName = _bucket, Key = key }, cancellationToken);
            return response.ContentLength;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Streams a local file to <paramref name="key"/>, replacing any object there.</summary>
    public async Task UploadAsync(string key, string filePath, string contentType, CancellationToken cancellationToken)
    {
        await _client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _bucket,
                Key = key,
                FilePath = filePath,
                ContentType = contentType,
                // R2 does not support the streaming SigV4 payload signature, so over HTTPS the body
                // is sent unsigned and TLS protects it. The SDK refuses that over plain HTTP (the dev
                // Garage), where it signs the payload in chunks, which Garage supports.
                DisablePayloadSigning = _protocol == Protocol.HTTPS,
            },
            cancellationToken);
    }

    /// <summary>Downloads <paramref name="key"/> to a local file, replacing it.</summary>
    public async Task DownloadAsync(string key, string filePath, CancellationToken cancellationToken)
    {
        using var response = await _client.GetObjectAsync(
            new GetObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
        await response.WriteResponseStreamToFileAsync(filePath, append: false, cancellationToken);
    }

    /// <summary>Deletes <paramref name="key"/>. Deleting a missing object succeeds.</summary>
    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
    }

    public void Dispose() => _client.Dispose();

    private async Task<PresignedUrl> PresignAsync(GetPreSignedUrlRequest request, TimeSpan lifetime)
    {
        var expiresAt = _time.GetUtcNow() + lifetime;
        request.BucketName = _bucket;
        request.Protocol = _protocol;
        request.Expires = expiresAt.UtcDateTime;
        var url = await _client.GetPreSignedURLAsync(request);
        return new PresignedUrl(new Uri(url), expiresAt);
    }
}
