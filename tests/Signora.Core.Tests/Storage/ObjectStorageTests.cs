using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Signora.Core.Tests.Storage;

/// <summary>The S3 operations against Garage (infrastructure.md §6, §6.1; security.md MEDIA-2).</summary>
public sealed class ObjectStorageTests(GarageFixture garage) : IClassFixture<GarageFixture>
{
    private static readonly HttpClient Http = new();

    [Fact]
    public async Task Presigned_put_uploads_the_object_and_head_reports_its_size()
    {
        var key = NewKey();
        var body = RandomNumberGenerator.GetBytes(4096);
        var upload = await garage.Storage.PresignPutAsync(key, "video/mp4", TimeSpan.FromHours(1));

        using var response = await PutAsync(upload.Url, body, "video/mp4");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(4096, await garage.Storage.GetSizeAsync(key, Cancel));
    }

    [Fact]
    public async Task Presigned_put_refuses_another_content_type()
    {
        var key = NewKey();
        var upload = await garage.Storage.PresignPutAsync(key, "image/png", TimeSpan.FromHours(1));

        using var response = await PutAsync(upload.Url, [1, 2, 3], "text/html");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(await garage.Storage.GetSizeAsync(key, Cancel));
    }

    [Fact]
    public async Task Presigned_get_returns_the_bytes()
    {
        var key = NewKey();
        var body = RandomNumberGenerator.GetBytes(1000);
        await UploadAsync(key, body);
        var download = await garage.Storage.PresignGetAsync(key, TimeSpan.FromMinutes(15));

        Assert.Equal(body, await Http.GetByteArrayAsync(download.Url, Cancel));
    }

    [Fact]
    public async Task Expired_presigned_get_is_refused()
    {
        var key = NewKey();
        await UploadAsync(key, [1, 2, 3]);
        var download = await garage.Storage.PresignGetAsync(key, TimeSpan.FromSeconds(2));
        using (var fresh = await Http.GetAsync(download.Url, Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        }

        await Task.Delay(TimeSpan.FromSeconds(3.5), Cancel);
        using var expired = await Http.GetAsync(download.Url, Cancel);

        // Garage answers 400 ("Date is too old"), R2 403.
        Assert.Contains(expired.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.Forbidden });
    }

    [Fact]
    public async Task Presigned_url_expiry_is_the_requested_lifetime()
    {
        var before = DateTimeOffset.UtcNow;

        var download = await garage.Storage.PresignGetAsync(NewKey(), TimeSpan.FromMinutes(15));

        Assert.InRange(download.ExpiresAt, before.AddMinutes(15), DateTimeOffset.UtcNow.AddMinutes(15));
        Assert.Contains("X-Amz-Expires=900", download.Url.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Upload_download_and_delete_round_trip_through_files()
    {
        var key = NewKey();
        var body = RandomNumberGenerator.GetBytes(256 * 1024);
        var source = Path.GetTempFileName();
        var target = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(source, body, Cancel);

            await garage.Storage.UploadAsync(key, source, "image/webp", Cancel);
            Assert.Equal(body.Length, await garage.Storage.GetSizeAsync(key, Cancel));

            await garage.Storage.DownloadAsync(key, target, Cancel);
            Assert.Equal(body, await File.ReadAllBytesAsync(target, Cancel));

            await garage.Storage.DeleteAsync(key, Cancel);
            Assert.Null(await garage.Storage.GetSizeAsync(key, Cancel));
        }
        finally
        {
            File.Delete(source);
            File.Delete(target);
        }
    }

    [Fact]
    public async Task Head_of_a_missing_object_is_null()
    {
        Assert.Null(await garage.Storage.GetSizeAsync(NewKey(), Cancel));
    }

    [Fact]
    public async Task Presigned_url_never_prints_its_signature()
    {
        var upload = await garage.Storage.PresignPutAsync(NewKey(), "video/mp4", TimeSpan.FromHours(1));

        Assert.Contains("X-Amz-Signature=", upload.Url.Query, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Amz", upload.ToString(), StringComparison.Ordinal);
        Assert.Contains("?[redacted]", upload.ToString(), StringComparison.Ordinal);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string NewKey() => $"originals/{Guid.CreateVersion7()}/{Guid.CreateVersion7()}";

    private static async Task<HttpResponseMessage> PutAsync(Uri url, byte[] body, string contentType)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return await Http.PutAsync(url, content, Cancel);
    }

    private async Task UploadAsync(string key, byte[] body)
    {
        var upload = await garage.Storage.PresignPutAsync(key, "application/octet-stream", TimeSpan.FromMinutes(5));
        using var response = await PutAsync(upload.Url, body, "application/octet-stream");
        response.EnsureSuccessStatusCode();
    }
}
