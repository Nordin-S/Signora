using Microsoft.Extensions.Configuration;

namespace Signora.Core.Storage;

/// <summary>
/// The S3 endpoint and credentials (infrastructure.md §6 and §7): <c>Storage:ServiceUrl</c>,
/// <c>Storage:Bucket</c>, <c>Storage:AccessKeyId</c>, <c>Storage:SecretAccessKeyFile</c> (the secret
/// is read from that file, never from configuration) and <c>Storage:ForcePathStyle</c> (default true).
/// </summary>
internal sealed class StorageSettings
{
    public required Uri ServiceUrl { get; init; }
    public required string Bucket { get; init; }
    public required string AccessKeyId { get; init; }
    public required string SecretAccessKey { get; init; }
    public bool ForcePathStyle { get; init; } = true;

    public static StorageSettings From(IConfiguration configuration)
    {
        var serviceUrl = Required(configuration, "Storage:ServiceUrl");
        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("Storage:ServiceUrl must be an absolute http(s) URL.");
        }

        return new StorageSettings
        {
            ServiceUrl = uri,
            Bucket = Required(configuration, "Storage:Bucket"),
            AccessKeyId = Required(configuration, "Storage:AccessKeyId"),
            // Secret files usually end with a newline.
            SecretAccessKey = File.ReadAllText(Required(configuration, "Storage:SecretAccessKeyFile")).TrimEnd('\r', '\n'),
            ForcePathStyle = configuration["Storage:ForcePathStyle"] is not { Length: > 0 } forcePathStyle
                || (bool.TryParse(forcePathStyle, out var value)
                    ? value
                    : throw new InvalidOperationException("Storage:ForcePathStyle must be true or false.")),
        };
    }

    /// <summary>Never the secret.</summary>
    public override string ToString() => $"{ServiceUrl} bucket {Bucket}";

    private static string Required(IConfiguration configuration, string key) =>
        configuration[key] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"{key} is not configured.");
}
