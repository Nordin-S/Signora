using Microsoft.Extensions.Configuration;
using Signora.Core.Storage;

namespace Signora.Core.Tests.Storage;

public sealed class StorageSettingsTests
{
    [Fact]
    public void Secret_is_read_from_its_file_without_the_newline_and_never_printed()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, " s3cret-key\r\n");

            var settings = StorageSettings.From(Configuration(Valid(file)));

            Assert.Equal("s3cret-key", settings.SecretAccessKey);
            Assert.Equal(new Uri("https://account.r2.cloudflarestorage.com"), settings.ServiceUrl);
            Assert.True(settings.ForcePathStyle);
            Assert.DoesNotContain("s3cret", settings.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("Storage:ServiceUrl")]
    [InlineData("Storage:Bucket")]
    [InlineData("Storage:AccessKeyId")]
    [InlineData("Storage:SecretAccessKeyFile")]
    public void Missing_setting_fails_fast(string key)
    {
        var values = Valid("/nonexistent");
        values[key] = null;

        var error = Assert.Throws<InvalidOperationException>(() => StorageSettings.From(Configuration(values)));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_secret_file_fails_fast()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "\n");

            var error = Assert.Throws<InvalidOperationException>(() => StorageSettings.From(Configuration(Valid(file))));

            Assert.Contains("Storage:SecretAccessKeyFile", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Relative_secret_file_is_resolved_against_the_base_directory()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "storage_secret_key"), "relative-secret\n");

            var settings = StorageSettings.From(Configuration(Valid("storage_secret_key")), directory);

            Assert.Equal("relative-secret", settings.SecretAccessKey);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Http_service_url_is_allowed_for_the_dev_store()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "secret");
            var values = Valid(file);
            values["Storage:ServiceUrl"] = "http://localhost:9000";

            Assert.Equal(new Uri("http://localhost:9000/"), StorageSettings.From(Configuration(values)).ServiceUrl);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData("account.r2.cloudflarestorage.com")]
    [InlineData("ftp://account.r2.cloudflarestorage.com")]
    [InlineData("https://account.r2.cloudflarestorage.com/signora-media")]
    [InlineData("https://account.r2.cloudflarestorage.com/?x=1")]
    public void Service_url_must_be_absolute_http(string serviceUrl)
    {
        var values = Valid("/nonexistent");
        values["Storage:ServiceUrl"] = serviceUrl;

        var error = Assert.Throws<InvalidOperationException>(() => StorageSettings.From(Configuration(values)));

        Assert.Contains("Storage:ServiceUrl", error.Message, StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> Valid(string secretFile) => new()
    {
        ["Storage:ServiceUrl"] = "https://account.r2.cloudflarestorage.com",
        ["Storage:Bucket"] = "signora-media",
        ["Storage:AccessKeyId"] = "key-id",
        ["Storage:SecretAccessKeyFile"] = secretFile,
    };

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
