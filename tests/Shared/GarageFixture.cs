using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Signora.Core.Storage;

namespace Signora.Testing;

/// <summary>
/// Garage set up like the dev stack (docker-compose.dev.yml, infrastructure.md §11): single node,
/// region <c>auto</c>, the access key and bucket created on start. The client is configured through
/// <c>Storage:*</c>, with the secret from a file, as in production. Shared source (tests/Shared): the
/// API tests pass <see cref="Settings"/> to the API they start.
/// </summary>
public sealed class GarageFixture : IAsyncLifetime
{
    /// <summary>Keep in step with docker-compose.dev.yml.</summary>
    private const string Image = "dxflrs/garage:v2.5.0@sha256:677e5b758e4425a325b811c425c026bf35a4bf42f7ddbaa773de3f4fd779a5a5";
    private const string AccessKeyId = "GK0123456789abcdef01234567";
    private const string SecretAccessKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    public const string Bucket = "signora-media";

    private readonly IContainer _container = new ContainerBuilder(Image)
        .WithCommand("/garage", "server", "--single-node", "--default-bucket")
        .WithEnvironment("GARAGE_RPC_SECRET", "4f353832081150d06eab5451e67db0170ddb347328a4597d0e962b01289625d1")
        .WithEnvironment("GARAGE_DEFAULT_ACCESS_KEY", AccessKeyId)
        .WithEnvironment("GARAGE_DEFAULT_SECRET_KEY", SecretAccessKey)
        .WithEnvironment("GARAGE_DEFAULT_BUCKET", Bucket)
        .WithResourceMapping(new FileInfo(Path.Combine(AppContext.BaseDirectory, "Storage", "garage.toml")), "/etc/")
        .WithPortBinding(3900, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("/garage", "health"))
        .Build();

    private readonly string _secretFile = Path.Combine(Path.GetTempPath(), "signora-storage-" + Guid.CreateVersion7().ToString("N"));

    public ObjectStorage Storage { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        await File.WriteAllTextAsync(_secretFile, SecretAccessKey + "\n");
        Storage = Create(Bucket);

        // Healthy is not yet ready: the key and bucket are created right after the layout. Wait
        // until an object can be written to the bucket.
        var probe = Path.Combine(Path.GetTempPath(), "signora-probe-" + Guid.CreateVersion7().ToString("N"));
        await File.WriteAllTextAsync(probe, "ready");
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await Storage.UploadAsync("ready-check", probe, "text/plain", CancellationToken.None);
                    await Storage.DeleteAsync("ready-check", CancellationToken.None);
                    return;
                }
                catch (AmazonS3Exception) when (attempt < 50)
                {
                    await Task.Delay(200);
                }
            }
        }
        finally
        {
            File.Delete(probe);
        }
    }

    /// <summary>
    /// A client of the same store for another bucket (the caller disposes it), registered the way
    /// the apps register it.
    /// </summary>
    public ObjectStorage Create(string bucket) =>
        new ServiceCollection()
            .AddSignoraStorage(new ConfigurationBuilder().AddInMemoryCollection(Settings(bucket)).Build())
            .BuildServiceProvider()
            .GetRequiredService<ObjectStorage>();

    /// <summary>The <c>Storage:*</c> settings of this store.</summary>
    public Dictionary<string, string?> Settings(string bucket = Bucket) => new()
    {
        ["Storage:ServiceUrl"] = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(3900)}",
        ["Storage:Bucket"] = bucket,
        ["Storage:AccessKeyId"] = AccessKeyId,
        ["Storage:SecretAccessKeyFile"] = _secretFile,
    };

    public async ValueTask DisposeAsync()
    {
        Storage?.Dispose();
        File.Delete(_secretFile);
        await _container.DisposeAsync();
    }
}
