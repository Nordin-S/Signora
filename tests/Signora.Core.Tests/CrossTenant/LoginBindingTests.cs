using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Tenancy;
using Signora.Testing;

namespace Signora.Core.Tests.CrossTenant;

public sealed class LoginBindingTests(PostgresFixture postgres)
{
    private const string Issuer = "https://idp.example.com/";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_binding_committed_between_the_two_lookups_is_a_login_not_a_denial()
    {
        var tenant = await postgres.TenantAsync();
        var subject = "subject-" + Guid.CreateVersion7();
        // Another login of the same person (a second tab) commits its binding right after this
        // login's subject lookup missed, and before its email lookup runs.
        var concurrentLogin = new AfterFirstQuery(async () =>
        {
            await using var other = postgres.CreateContext();
            await other.Users.Where(u => u.Id == tenant.User.Id).ExecuteUpdateAsync(
                s => s.SetProperty(u => u.OidcIssuer, Issuer).SetProperty(u => u.OidcSubject, subject), Ct);
        });
        await using var db = CreateContext(concurrentLogin);

        var result = await new LoginBinding(db, TimeProvider.System).BindAsync(
            new OidcIdentity(Issuer, subject, tenant.User.Email, EmailVerified: true, DisplayName: null), Ct);

        Assert.True(concurrentLogin.Ran);
        Assert.Null(result.Denial);
        Assert.Equal(tenant.User.Id, result.User?.Id);
        Assert.False(result.Bound);
        // Logged in like any bound user: last_login_at written, the binding untouched.
        await using var check = postgres.CreateContext();
        var user = await check.Users.SingleAsync(u => u.Id == tenant.User.Id, Ct);
        Assert.NotNull(user.LastLoginAt);
        Assert.Equal((Issuer, subject), (user.OidcIssuer, user.OidcSubject));
    }

    [Theory]
    [InlineData(Issuer, "someone-else")]               // same IdP, another person
    [InlineData("https://other-idp.example.com/", null)] // another IdP, same subject string
    public async Task A_user_bound_to_another_identity_is_still_denied(string boundIssuer, string? boundSubject)
    {
        var tenant = await postgres.TenantAsync();
        var subject = "subject-" + Guid.CreateVersion7();
        await using (var other = postgres.CreateContext())
        {
            await other.Users.Where(u => u.Id == tenant.User.Id).ExecuteUpdateAsync(
                s => s.SetProperty(u => u.OidcIssuer, boundIssuer).SetProperty(u => u.OidcSubject, boundSubject ?? subject), Ct);
        }

        await using var db = postgres.CreateContext();
        var result = await new LoginBinding(db, TimeProvider.System).BindAsync(
            new OidcIdentity(Issuer, subject, tenant.User.Email, EmailVerified: true, DisplayName: null), Ct);

        Assert.Equal(LoginDenial.UnknownUser, result.Denial);
    }

    private SignoraDbContext CreateContext(IInterceptor interceptor)
    {
        var options = new DbContextOptionsBuilder<SignoraDbContext>();
        DatabaseSetup.Configure(options, postgres.AppConnectionString, new TimestampInterceptor(TimeProvider.System));
        options.AddInterceptors(interceptor);
        return new SignoraDbContext(options.Options, new TenantContext());
    }

    /// <summary>Runs <paramref name="action"/> once, after the context's first query has executed.</summary>
    private sealed class AfterFirstQuery(Func<Task> action) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                await action();
            }

            return result;
        }
    }
}
