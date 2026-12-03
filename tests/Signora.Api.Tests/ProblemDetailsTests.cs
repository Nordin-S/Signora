using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Signora.Api.Hosting;

namespace Signora.Api.Tests;

public sealed class ProblemDetailsTests
{
    private sealed record Thing(string Name);

    private static void MapEndpoints(WebApplication app)
    {
        var api = app.MapAppApi();
        api.MapPost("/validate", () => TypedResults.ValidationProblem(
            new Dictionary<string, string[]> { ["name"] = ["Name is required."] }));
        api.MapPost("/things", (Thing thing) => thing);
        api.MapGet("/boom", string () => throw new InvalidOperationException("secret detail"));
        api.MapGet("/storage-denied", string () => throw new AmazonS3Exception("Error making request with Error Code Forbidden") { StatusCode = HttpStatusCode.Forbidden });
        api.MapGet("/storage-busy", string () => throw new AmazonS3Exception("SlowDown") { StatusCode = HttpStatusCode.ServiceUnavailable });
        app.MapDeviceApi().MapGet("/storage-busy", string () => throw new AmazonClientException("unreachable", new HttpRequestException("refused")));
        api.MapDelete("/in-use", () => TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Resource is in use",
            extensions: new Dictionary<string, object?> { ["code"] = "in_use" }));
    }

    /// <summary>An unsafe request with valid antiforgery tokens: these tests are about the problem body.</summary>
    private static HttpRequestMessage Unsafe(WebApplication app, HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, $"{TestApi.AppHost}/api/v1{path}") { Content = content };
        TestAuth.AddAntiforgery(request, app, TestApi.SignedInUser);
        return request;
    }

    private static async Task<JsonElement> ReadProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal("https://signora.dev/errors/" + code, body.GetProperty("type").GetString());
        Assert.Matches("^[0-9a-f]{32}$", body.GetProperty("traceId").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("title").GetString()));
        return body;
    }

    [Fact]
    public async Task Unknown_route_is_404_not_found()
    {
        await using var app = await TestApi.StartAsync(MapEndpoints, signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync($"{TestApi.AppHost}/api/v1/nope", TestContext.Current.CancellationToken);

        await ReadProblemAsync(response, HttpStatusCode.NotFound, "not_found");
    }

    [Fact]
    public async Task Validation_errors_are_400_with_an_errors_map()
    {
        await using var app = await TestApi.StartAsync(MapEndpoints, signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Unsafe(app, HttpMethod.Post, "/validate"), TestContext.Current.CancellationToken);

        var body = await ReadProblemAsync(response, HttpStatusCode.BadRequest, "validation_failed");
        Assert.Equal("Name is required.", body.GetProperty("errors").GetProperty("name")[0].GetString());
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task Malformed_json_is_400(string environment)
    {
        await using var app = await TestApi.StartAsync(MapEndpoints, environment, signedIn: true);
        using var client = app.GetTestClient();
        using var content = new StringContent("{ not json", Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(Unsafe(app, HttpMethod.Post, "/things", content), TestContext.Current.CancellationToken);

        await ReadProblemAsync(response, HttpStatusCode.BadRequest, "validation_failed");
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task Unhandled_exception_is_500_without_details(string environment)
    {
        await using var app = await TestApi.StartAsync(MapEndpoints, environment, signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync($"{TestApi.AppHost}/api/v1/boom", TestContext.Current.CancellationToken);

        await ReadProblemAsync(response, HttpStatusCode.InternalServerError, "internal_error");
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("secret detail", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("InvalidOperationException", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("ProblemDetailsTests", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Endpoint_codes_are_kept()
    {
        await using var app = await TestApi.StartAsync(MapEndpoints, signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(Unsafe(app, HttpMethod.Delete, "/in-use"), TestContext.Current.CancellationToken);

        var body = await ReadProblemAsync(response, HttpStatusCode.Conflict, "in_use");
        Assert.Equal("Resource is in use", body.GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_transient_object_store_failure_is_503_storage_unavailable_with_Retry_After_on_the_management_host()
    {
        await using var app = await TestApi.StartAsync(MapEndpoints, signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync($"{TestApi.AppHost}/api/v1/storage-busy", TestContext.Current.CancellationToken);

        await ReadProblemAsync(response, HttpStatusCode.ServiceUnavailable, "storage_unavailable");
        Assert.Equal("5", Assert.Single(response.Headers.GetValues("Retry-After")));
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("SlowDown", raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_the_device_host_storage_unavailable_has_no_Retry_After_so_the_agent_backs_off_by_itself()
    {
        await using var app = await TestApi.StartAsync(MapEndpoints, signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync($"{TestApi.DeviceHost}/device/v1/storage-busy", TestContext.Current.CancellationToken);

        await ReadProblemAsync(response, HttpStatusCode.ServiceUnavailable, "storage_unavailable");
        Assert.False(response.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task A_client_or_configuration_error_of_the_object_store_stays_a_500()
    {
        await using var app = await TestApi.StartAsync(MapEndpoints, signedIn: true);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync($"{TestApi.AppHost}/api/v1/storage-denied", TestContext.Current.CancellationToken);

        await ReadProblemAsync(response, HttpStatusCode.InternalServerError, "internal_error");
        Assert.False(response.Headers.Contains("Retry-After"));
    }
}
