using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Signora.Api.Auth;
using Signora.Api.Hosting;
using Signora.Core.Audit;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Auth;

/// <summary>The whole OIDC login against the mock IdP (api-spec.md §3, database-schema.md §2.1).</summary>
public sealed class LoginTests(PostgresFixture postgres, MockIdp idp)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Login_sends_prompt_to_the_idp_only_for_the_allow_listed_value()
    {
        // One app for all cases: every app instance leaves a Npgsql pool open on the shared container.
        var database = await postgres.CreateDatabaseAsync();
        await using var app = await StartAsync(database);
        using var browser = new Browser(app);

        (string Query, string? Expected)[] cases =
        [
            ("?prompt=select_account", "select_account"),
            ("", null),
            ("?prompt=none", null),
            ("?prompt=login", null),
            ("?prompt=SELECT_ACCOUNT", null),
            ("?prompt=select_account%20login", null),
        ];
        foreach (var (query, expected) in cases)
        {
            using var login = await browser.GetAsync("/auth/login" + query);

            Assert.True(login.StatusCode == HttpStatusCode.Found, $"/auth/login{query}: {login.StatusCode}");
            var authorize = System.Web.HttpUtility.ParseQueryString(login.Headers.Location!.Query);
            Assert.True(expected == authorize["prompt"], $"/auth/login{query}: prompt was '{authorize["prompt"]}', expected '{expected}'");
        }
    }

    [Fact]
    public async Task The_bootstrap_owner_logs_in_and_lands_on_the_return_url()
    {
        var database = await postgres.CreateDatabaseAsync();
        await using var app = await StartAsync(database, bootstrap: ("Bootstrap AB", "Owner@Example.com"));
        using var browser = new Browser(app);

        using var callback = await browser.LoginAsync(
            "owner-subject", new { email = "owner@example.com", email_verified = true, name = "Olga Owner" }, "/devices?status=offline");

        Assert.Equal(HttpStatusCode.Found, callback.StatusCode);
        Assert.Equal("/devices?status=offline", callback.Headers.Location?.ToString());
        var session = browser.Cookie(AuthSetup.SessionCookie);
        Assert.NotNull(session);
        Assert.True(session.Secure && session.HttpOnly);

        var me = await GetMeAsync(browser);
        Assert.Equal("owner", me.Role);
        Assert.Equal("owner@example.com", me.User.Email);
        Assert.Equal("Olga Owner", me.User.DisplayName);
        Assert.Equal("Bootstrap AB", me.Organization.Name);
        Assert.True(me.User.IsPlatformAdmin);
        using (var releases = await browser.GetAsync("/api/v1/system/player-releases"))
        {
            Assert.Equal(HttpStatusCode.OK, releases.StatusCode);
        }

        // A second start finds the organization and creates nothing.
        await using (var restarted = await StartAsync(database, bootstrap: ("Other AB", "other@example.com")))
        {
        }

        await using var db = PostgresFixture.CreateContext(database, me.Organization.Id);
        Assert.Equal(1, await db.Organizations.CountAsync(Ct));
        Assert.Equal(["auth.login", "member.added"], await db.AuditLog.OrderBy(a => a.Action).Select(a => a.Action).ToListAsync(Ct));

        // The grant is a platform event: no organization, visible only to platform admins.
        await using var admin = PostgresFixture.CreateContext(database, me.Organization.Id, isPlatformAdmin: true);
        var grant = await admin.AuditLog.SingleAsync(a => a.Action == "user.platform_admin_granted", Ct);
        Assert.Null(grant.OrganizationId);
        Assert.Equal(me.User.Id, grant.TargetId);
    }

    /// <summary>Issue #24: the key ring is in the database, so a restart (a new app on the same database) keeps sessions.</summary>
    [Fact]
    public async Task A_session_survives_an_api_restart()
    {
        var database = await postgres.CreateDatabaseAsync();
        var bootstrap = ("Restart AB", "owner@example.com");
        Cookie session;
        await using (var first = await StartAsync(database, bootstrap))
        {
            using var browser = new Browser(first);
            using var callback = await browser.LoginAsync("restart-owner", new { email = "owner@example.com", email_verified = true });
            Assert.Equal(HttpStatusCode.Found, callback.StatusCode);
            session = browser.Cookie(AuthSetup.SessionCookie)!;
            Assert.NotNull(session);
        }

        await using var second = await StartAsync(database, bootstrap);
        using var restarted = new Browser(second);
        restarted.Cookies.Add(new Uri(TestApi.PublicAppUrl), new Cookie(session.Name, session.Value, "/"));

        var me = await GetMeAsync(restarted);
        Assert.Equal("owner@example.com", me.User.Email);

        await using var db = PostgresFixture.CreateContext(database, null, isPlatformAdmin: true);
        Assert.Equal(1, await db.DataProtectionKeys.CountAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reused_user_becomes_the_bootstrap_owner_and_a_platform_admin(bool alreadyAdmin)
    {
        var database = await postgres.CreateDatabaseAsync();
        var email = Seed.UniqueEmail();
        Guid userId;
        await using (var seed = PostgresFixture.CreateContext(database, null, isPlatformAdmin: true))
        {
            var user = seed.Users.Add(new AppUser { Email = email, IsPlatformAdmin = alreadyAdmin }).Entity;
            await seed.SaveChangesAsync(Ct);
            userId = user.Id;
        }

        await using (var app = await StartAsync(database, bootstrap: ("Reuse AB", email.ToUpperInvariant())))
        {
        }

        await using var db = PostgresFixture.CreateContext(database, Guid.CreateVersion7(), isPlatformAdmin: true);
        var reused = await db.Users.SingleAsync(u => u.Email == email, Ct);
        Assert.Equal(userId, reused.Id);
        Assert.True(reused.IsPlatformAdmin);
        Assert.Equal(alreadyAdmin ? 0 : 1, await db.AuditLog.CountAsync(a => a.Action == "user.platform_admin_granted" && a.TargetId == userId, Ct));
    }

    [Theory]
    [InlineData("/devices/claim", "/no-access?returnUrl=%2Fdevices%2Fclaim")]
    [InlineData("//evil.example.com", "/no-access")]
    public async Task A_denied_login_returns_to_no_access_with_the_validated_return_url(string returnUrl, string expected)
    {
        await using var app = await StartAsync();
        using var browser = new Browser(app);

        using var callback = await browser.LoginAsync(Subject(), new { email = Seed.UniqueEmail(), email_verified = true }, returnUrl);

        Assert.Equal(HttpStatusCode.Found, callback.StatusCode);
        Assert.Equal(expected, callback.Headers.Location?.ToString());
    }

    [Fact]
    public async Task An_unknown_email_is_denied_and_audited()
    {
        var email = Seed.UniqueEmail();
        await using var app = await StartAsync();
        using var browser = new Browser(app);

        using var callback = await browser.LoginAsync(Subject(), new { email, email_verified = true });

        Assert.Equal(HttpStatusCode.Found, callback.StatusCode);
        Assert.Equal(Login.NoAccessPath, callback.Headers.Location?.ToString());
        Assert.Null(browser.Cookie(AuthSetup.SessionCookie));
        var denied = await DeniedLoginAsync(email);
        Assert.Equal("unknown_user", denied.Reason);
        Assert.Null(denied.Row.OrganizationId);
        Assert.Equal(ActorType.User, denied.Row.ActorType);
        Assert.Null(denied.Row.ActorUserId);
    }

    [Fact]
    public async Task A_pre_created_email_binds_on_first_login_and_the_subject_binds_after()
    {
        var tenant = await postgres.TenantAsync(Role.Editor);
        var subject = Subject();
        await using var app = await StartAsync();
        using var browser = new Browser(app);

        // Case does not matter: emails compare lowercased.
        using var callback = await browser.LoginAsync(subject, new { email = tenant.User.Email.ToUpperInvariant(), email_verified = true }, "/media");

        Assert.Equal("/media", callback.Headers.Location?.ToString());
        var me = await GetMeAsync(browser);
        Assert.Equal((tenant.User.Id, tenant.Organization.Id, "editor"), (me.User.Id, me.Organization.Id, me.Role));
        Assert.False(me.User.IsPlatformAdmin);
        using (var releases = await browser.GetAsync("/api/v1/system/player-releases"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, releases.StatusCode);
        }

        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            var user = await db.Users.SingleAsync(u => u.Id == tenant.User.Id, Ct);
            Assert.Equal((idp.Issuer, subject), (user.OidcIssuer, user.OidcSubject));
            Assert.NotNull(user.LastLoginAt);
            var login = await db.AuditLog.SingleAsync(a => a.Action == "auth.login" && a.ActorUserId == user.Id, Ct);
            Assert.Equal(tenant.Organization.Id, login.OrganizationId);
            Assert.True(JsonDocument.Parse(login.Details).RootElement.GetProperty("bound").GetBoolean());
        }

        // Bound: the subject alone signs in, whatever the IdP now says about the email.
        using var again = new Browser(app);
        using var second = await again.LoginAsync(subject, new { email = "changed@example.com", email_verified = false });
        Assert.Equal("/", second.Headers.Location?.ToString());
    }

    [Fact]
    public async Task An_unverified_email_does_not_bind()
    {
        var tenant = await postgres.TenantAsync();
        await using var app = await StartAsync();
        using var browser = new Browser(app);

        using var callback = await browser.LoginAsync(Subject(), new { email = tenant.User.Email, email_verified = false });

        Assert.Equal(Login.NoAccessPath, callback.Headers.Location?.ToString());
        Assert.Equal("email_not_verified", (await DeniedLoginAsync(tenant.User.Email)).Reason);
        await using var db = postgres.CreateContext();
        Assert.Null((await db.Users.SingleAsync(u => u.Id == tenant.User.Id, Ct)).OidcSubject);
    }

    [Fact]
    public async Task Concurrent_logins_of_one_user_all_succeed()
    {
        var tenant = await postgres.TenantAsync();
        var subject = Subject();
        await using var app = await StartAsync();
        using (var first = new Browser(app))
        {
            using var bound = await first.LoginAsync(subject, new { email = tenant.User.Email, email_verified = true });
            Assert.Equal("/", bound.Headers.Location?.ToString());
        }

        // Two tabs, or a phone and a laptop: both update last_login_at at once.
        var browsers = Enumerable.Range(0, 6).Select(_ => new Browser(app)).ToList();
        var logins = await Task.WhenAll(browsers.Select(b => b.LoginAsync(subject, new { email = tenant.User.Email, email_verified = true })));

        Assert.All(logins, login => Assert.Equal("/", login.Headers.Location?.ToString()));
        foreach (var disposable in logins.Cast<IDisposable>().Concat(browsers))
        {
            disposable.Dispose();
        }
    }

    [Fact]
    public async Task Concurrent_first_logins_of_an_unbound_user_all_succeed()
    {
        var tenant = await postgres.TenantAsync();
        var subject = Subject();
        await using var app = await StartAsync();

        var browsers = Enumerable.Range(0, 4).Select(_ => new Browser(app)).ToList();
        var logins = await Task.WhenAll(browsers.Select(b => b.LoginAsync(subject, new { email = tenant.User.Email, email_verified = true })));

        Assert.All(logins, login => Assert.Equal("/", login.Headers.Location?.ToString()));
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        Assert.Equal(subject, (await db.Users.SingleAsync(u => u.Id == tenant.User.Id, Ct)).OidcSubject);
        Assert.Equal(4, await db.AuditLog.CountAsync(a => a.Action == "auth.login" && a.ActorUserId == tenant.User.Id, Ct));
        foreach (var disposable in logins.Cast<IDisposable>().Concat(browsers))
        {
            disposable.Dispose();
        }
    }

    [Fact]
    public async Task A_denied_login_does_not_bind_the_user()
    {
        // Pre-created, but without a membership.
        var user = await postgres.UserAsync();
        await using var app = await StartAsync();
        using var browser = new Browser(app);

        using var callback = await browser.LoginAsync(Subject(), new { email = user.Email, email_verified = true });

        Assert.Equal(Login.NoAccessPath, callback.Headers.Location?.ToString());
        Assert.Equal("no_membership", (await DeniedLoginAsync(user.Email)).Reason);
        await using var db = postgres.CreateContext();
        var stored = await db.Users.SingleAsync(u => u.Id == user.Id, Ct);
        Assert.Null(stored.OidcSubject);
        Assert.Null(stored.LastLoginAt);
    }

    [Fact]
    public async Task A_user_bound_to_one_subject_is_not_taken_over_by_another()
    {
        var tenant = await postgres.TenantAsync();
        await using var app = await StartAsync();
        using (var first = new Browser(app))
        {
            using var bound = await first.LoginAsync(Subject(), new { email = tenant.User.Email, email_verified = true });
            Assert.Equal("/", bound.Headers.Location?.ToString());
        }

        using var other = new Browser(app);
        using var callback = await other.LoginAsync(Subject(), new { email = tenant.User.Email, email_verified = true });

        Assert.Equal(Login.NoAccessPath, callback.Headers.Location?.ToString());
    }

    [Fact]
    public async Task The_role_is_re_read_from_membership_and_a_removed_member_is_signed_out()
    {
        var tenant = await postgres.TenantAsync(Role.Owner);
        await using var app = await StartAsync();
        using var browser = await SignedInAsync(app, tenant);
        var cache = (MemoryCache)app.Services.GetRequiredService<IMemoryCache>();
        Assert.Equal("owner", (await GetMeAsync(browser)).Role);

        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            await db.Memberships.Where(m => m.Id == tenant.Membership.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Role, Role.Viewer), Ct);
        }

        // Within the cache window the old role holds; after it, the new one.
        Assert.Equal("owner", (await GetMeAsync(browser)).Role);
        cache.Compact(1.0);
        Assert.Equal("viewer", (await GetMeAsync(browser)).Role);

        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            await db.Memberships.Where(m => m.Id == tenant.Membership.Id).ExecuteDeleteAsync(Ct);
        }

        cache.Compact(1.0);
        using var me = await browser.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
        Assert.Null(browser.Cookie(AuthSetup.SessionCookie));
    }

    [Fact]
    public async Task An_unsafe_request_needs_the_antiforgery_header()
    {
        var tenant = await postgres.TenantAsync();
        await using var app = await StartAsync();
        using var browser = await SignedInAsync(app, tenant);
        await GetMeAsync(browser);
        var xsrf = browser.Cookie(AuthSetup.XsrfCookie);
        Assert.NotNull(xsrf);
        Assert.False(xsrf.HttpOnly);

        using var without = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/v1/probe"));
        var problem = await without.Content.ReadFromJsonAsync<Dictionary<string, object>>(Ct);
        Assert.Equal(HttpStatusCode.BadRequest, without.StatusCode);
        Assert.Equal("antiforgery_failed", problem?["code"].ToString());

        using var forged = new HttpRequestMessage(HttpMethod.Post, "/api/v1/probe");
        forged.Headers.Add(AuthSetup.XsrfHeader, "not-a-token");
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync(forged)).StatusCode);

        using var with = new HttpRequestMessage(HttpMethod.Post, "/api/v1/probe");
        with.Headers.Add(AuthSetup.XsrfHeader, xsrf.Value);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync(with)).StatusCode);
    }

    [Fact]
    public async Task Logout_needs_the_token_then_ends_the_session_at_the_idp()
    {
        var tenant = await postgres.TenantAsync();
        await using var app = await StartAsync();
        using var browser = await SignedInAsync(app, tenant);
        await GetMeAsync(browser);

        using var without = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/auth/logout"));
        Assert.Equal(HttpStatusCode.BadRequest, without.StatusCode);

        using var logout = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/auth/logout")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = browser.Cookie(AuthSetup.XsrfCookie)!.Value,
            }),
        });

        Assert.Equal(HttpStatusCode.Found, logout.StatusCode);
        var location = logout.Headers.Location!.ToString();
        Assert.StartsWith(idp.Issuer + "/endsession?", location, StringComparison.Ordinal);
        Assert.Contains("post_logout_redirect_uri=" + Uri.EscapeDataString(TestApi.PublicAppUrl + "/signed-out"), location, StringComparison.Ordinal);
        Assert.Contains("client_id=signora-tests", location, StringComparison.Ordinal);
        Assert.DoesNotContain("state=", location, StringComparison.Ordinal);
        Assert.Null(browser.Cookie(AuthSetup.SessionCookie));
        using var me = await browser.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }

    [Fact]
    public async Task A_callback_that_does_not_belong_to_a_login_goes_back_to_the_spa()
    {
        await using var app = await StartAsync();
        using var browser = new Browser(app);

        using var callback = await browser.GetAsync("/auth/callback?code=forged&state=forged");

        Assert.Equal(HttpStatusCode.Found, callback.StatusCode);
        Assert.Equal("/signed-out?error=sign_in_failed", callback.Headers.Location?.ToString());
    }

    private static async Task<Browser> SignedInAsync(WebApplication app, SeededTenant tenant)
    {
        var browser = new Browser(app);
        using var callback = await browser.LoginAsync(Subject(), new { email = tenant.User.Email, email_verified = true });
        Assert.Equal("/", callback.Headers.Location?.ToString());
        return browser;
    }

    private static async Task<MeBody> GetMeAsync(Browser browser)
    {
        using var response = await browser.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MeBody>(Ct))!;
    }

    private async Task<(AuditLog Row, string Reason)> DeniedLoginAsync(string email)
    {
        // Denied logins have no organization: only a platform admin sees them.
        await using var db = postgres.CreateContext(Guid.CreateVersion7(), isPlatformAdmin: true);
        var rows = await db.AuditLog.Where(a => a.Action == "auth.login_denied").ToListAsync(Ct);
        var row = rows.Single(r => JsonDocument.Parse(r.Details).RootElement.GetProperty("email").GetString() == email);
        return (row, JsonDocument.Parse(row.Details).RootElement.GetProperty("reason").GetString()!);
    }

    private static string Subject() => "subject-" + Guid.CreateVersion7();

    private Task<WebApplication> StartAsync(string? connectionString = null, (string Organization, string Owner)? bootstrap = null) =>
        TestApi.StartAsync(
            map: app => app.MapAppApi().MapPost("/probe", () => "ok"),
            connectionString: connectionString ?? postgres.AppConnectionString,
            configure: builder =>
            {
                builder.Configuration["Oidc:Authority"] = idp.Issuer;
                builder.Services.PostConfigure<OpenIdConnectOptions>(AuthSetup.OidcScheme, o => o.RequireHttpsMetadata = false);
                if (bootstrap is var (organization, owner))
                {
                    builder.Configuration["Bootstrap:OrganizationName"] = organization;
                    builder.Configuration["Bootstrap:OwnerEmail"] = owner;
                }
            });

    private sealed record MeBody(MeUserBody User, MeOrganizationBody Organization, string Role);

    private sealed record MeUserBody(Guid Id, string Email, string? DisplayName, bool IsPlatformAdmin);

    private sealed record MeOrganizationBody(Guid Id, string Name);
}
