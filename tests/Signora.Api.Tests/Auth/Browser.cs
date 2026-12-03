using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Signora.Api.Tests.Auth;

/// <summary>
/// A browser's view of a login: one cookie jar across the API (TestServer, at
/// <see cref="TestApi.PublicAppUrl"/>) and the real mock IdP. Redirects are not followed, so each
/// hop can be asserted.
/// </summary>
internal sealed class Browser : IDisposable
{
    private readonly HttpClient _app;
    private readonly HttpClient _idp;

    public Browser(WebApplication app)
    {
        _app = new HttpClient(new CookieJar(Cookies) { InnerHandler = app.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri(TestApi.PublicAppUrl),
        };
        _idp = new HttpClient(new CookieJar(Cookies) { InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false } });
    }

    public CookieContainer Cookies { get; } = new();

    public Cookie? Cookie(string name) => Cookies.GetCookies(new Uri(TestApi.PublicAppUrl))[name];

    /// <summary>
    /// <c>/auth/login</c> → the IdP's login form, submitted as <paramref name="subject"/> with
    /// <paramref name="claims"/> → <c>/auth/callback</c>. Returns the callback's response.
    /// </summary>
    public async Task<HttpResponseMessage> LoginAsync(string subject, object claims, string returnUrl = "/")
    {
        var ct = TestContext.Current.CancellationToken;
        using var login = await _app.GetAsync("/auth/login?returnUrl=" + Uri.EscapeDataString(returnUrl), ct);
        Assert.Equal(HttpStatusCode.Found, login.StatusCode);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = subject,
            ["claims"] = JsonSerializer.Serialize(claims),
        });
        using var signIn = await _idp.PostAsync(login.Headers.Location, form, ct);
        Assert.Equal(HttpStatusCode.Found, signIn.StatusCode);
        var callback = signIn.Headers.Location!;
        Assert.StartsWith(TestApi.PublicAppUrl + "/auth/callback?", callback.ToString(), StringComparison.Ordinal);

        return await _app.GetAsync(callback.PathAndQuery, ct);
    }

    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) =>
        _app.SendAsync(request, TestContext.Current.CancellationToken);

    public Task<HttpResponseMessage> GetAsync(string path) => _app.GetAsync(path, TestContext.Current.CancellationToken);

    public void Dispose()
    {
        _app.Dispose();
        _idp.Dispose();
    }

    private sealed class CookieJar(CookieContainer cookies) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var header = cookies.GetCookieHeader(request.RequestUri!);
            if (header.Length > 0)
            {
                request.Headers.Add("Cookie", header);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    cookies.SetCookies(request.RequestUri!, value);
                }
            }

            return response;
        }
    }
}
