using Signora.Core.Organizations;

namespace Signora.Testing;

/// <summary>An organization with one member.</summary>
public sealed record SeededTenant(Organization Organization, AppUser User, Membership Membership);

/// <summary>Rows most database tests start from, each with unique names so tests can share a database.</summary>
public static class Seed
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An unbound user (no OIDC identity yet), as an Owner pre-creates one.</summary>
    public static async Task<AppUser> UserAsync(this PostgresFixture postgres, string? email = null)
    {
        var user = new AppUser { Email = email ?? UniqueEmail() };
        await using var db = postgres.CreateContext();
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user;
    }

    /// <summary>A new organization whose only member, a new user, has <paramref name="role"/>.</summary>
    public static async Task<SeededTenant> TenantAsync(this PostgresFixture postgres, Role role = Role.Owner, string? email = null)
    {
        var organization = new Organization { Name = "Tenant " + Guid.CreateVersion7().ToString()[..8] };
        var user = new AppUser { Email = email ?? UniqueEmail() };
        await using (var db = postgres.CreateContext())
        {
            db.AddRange(organization, user);
            await db.SaveChangesAsync(Ct);
        }

        var membership = new Membership { UserId = user.Id, Role = role };
        await using (var db = postgres.CreateContext(organization.Id))
        {
            db.Memberships.Add(membership);
            await db.SaveChangesAsync(Ct);
        }

        return new SeededTenant(organization, user, membership);
    }

    public static string UniqueEmail() => $"{Guid.CreateVersion7()}@example.com";
}
