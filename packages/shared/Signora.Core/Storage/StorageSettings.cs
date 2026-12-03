using Microsoft.Extensions.Configuration;

namespace Signora.Core.Storage;

/// <summary>
/// The S3 endpoint and credentials (infrastructure.md §6 and §7): <c>Storage:ServiceUrl</c>,
/// <c>Storage:Bucket</c>, <c>Storage:AccessKeyId</c>, <c>Storage:SecretAccessKeyFile</c> (the secret
/// is read from that file, never from configuration) and <c>Storage:ForcePathStyle</c> (default true).
/// A relative secret file path is resolved against <c>baseDirectory</c>, the host's content root,
/// so the committed development settings work from any working directory.
/// </summary>
internal sealed class StorageSettings
{
    public required Uri ServiceUrl { get; init; }
    public required string Bucket { get; init; }
    public required string AccessKeyId { get; init; }
    public required string SecretAccessKey { get; init; }
    public bool ForcePathStyle { get; init; } = true;

    public static StorageSettings From(IConfiguration configuration, string? baseDirectory = null)
    {
        var serviceUrl = Required(configuration, "Storage:ServiceUrl");
        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
        {
            // The bucket is not part of the endpoint: path-style URLs add it themselves.
            throw new InvalidOperationException("Storage:ServiceUrl must be an absolute http(s) URL with no path or query.");
        }

        var bucket = Required(configuration, "Storage:Bucket");
        var accessKeyId = Required(configuration, "Storage:AccessKeyId");
        var secretAccessKey = File.ReadAllText(Path.Combine(baseDirectory ?? "", Required(configuration, "Storage:SecretAccessKeyFile"))).Trim();
        if (secretAccessKey.Length == 0)
        {
            throw new InvalidOperationException("Storage:SecretAccessKeyFile is empty.");
        }

        return new StorageSettings
        {
            ServiceUrl = uri,
            Bucket = bucket,
            AccessKeyId = accessKeyId,
            SecretAccessKey = secretAccessKey,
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
