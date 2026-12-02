using Microsoft.EntityFrameworkCore;
using Signora.Core.Audit;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Api.Auth;

/// <summary>
/// First start (database-schema.md §2.1): with <c>Bootstrap:OrganizationName</c> and
/// <c>Bootstrap:OwnerEmail</c> set and no organization yet, creates the organization and its owner,
/// who can then sign in by that email and becomes a platform admin (<c>is_platform_admin</c>). Never
/// fails startup: the API stays up and readiness reports the database.
/// </summary>
internal sealed partial class BootstrapOwner(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<BootstrapOwner> logger)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var name = configuration["Bootstrap:OrganizationName"]?.Trim();
        var email = configuration["Bootstrap:OwnerEmail"]?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(email))
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SignoraDbContext>();
            if ((await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
            {
                LogMigrationsPending(logger);
                return;
            }

            if (await db.Organizations.AnyAsync(cancellationToken))
            {
                return;
            }

            var organization = new Organization { Name = name };
#pragma warning disable CA1862 // ToLower() translates to lower(email) = @p, which uses app_user_email_key.
            var owner = await db.Users.SingleOrDefaultAsync(u => u.Email.ToLower() == email, cancellationToken)
                ?? db.Users.Add(new AppUser { Email = email }).Entity;
#pragma warning restore CA1862
            var grantPlatformAdmin = !owner.IsPlatformAdmin;
            owner.IsPlatformAdmin = true;
            db.Organizations.Add(organization);
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(organization.Id);
            var membership = db.Memberships.Add(new Membership { UserId = owner.Id, Role = Role.Owner }).Entity;
            new AuditTrail(db, SystemAuditActorSource.Instance).Record("member.added", membership, new Dictionary<string, object?>
            {
                ["userId"] = owner.Id,
                ["role"] = Role.Owner,
                ["bootstrap"] = true,
            });
            if (grantPlatformAdmin)
            {
                // The bootstrap owner is the platform operator of a self-hosted install (security.md): a platform event.
                new AuditTrail(db, SystemAuditActorSource.Instance).Record("user.platform_admin_granted", owner, new Dictionary<string, object?>
                {
                    ["bootstrap"] = true,
                }, platform: true);
            }

            await db.SaveChangesAsync(cancellationToken);
            LogBootstrapped(logger, organization.Id, owner.Id);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogFailed(logger, e);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(LogLevel.Warning, "Bootstrap skipped: database migrations are not applied")]
    private static partial void LogMigrationsPending(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Bootstrap created organization {OrganizationId} with owner {UserId}")]
    private static partial void LogBootstrapped(ILogger logger, Guid organizationId, Guid userId);

    [LoggerMessage(LogLevel.Error, "Bootstrap failed; it runs again on the next start")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
