using Microsoft.EntityFrameworkCore;
using Signora.Core.Audit;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;
using Signora.Testing;

namespace Signora.Core.Tests.Tenancy;

/// <summary>database-schema.md §3: filters on reads, the interceptor on writes, one place each.</summary>
public sealed class TenantIsolationTests(PostgresFixture postgres)
{
    /// <summary>Tables without organization_id, by design (database-schema.md §3).</summary>
    private static readonly string[] PlatformTables =
        ["organization", "app_user", "device_pairing", "device_auth_challenge", "player_release"];

    /// <summary>Production code; tests may bypass filters to check them.</summary>
    private static readonly string[] SourceRoots = ["apps", "packages"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Every_tenant_owned_entity_has_the_tenant_filter()
    {
        using var db = postgres.CreateContext();

        var entities = db.Model.GetEntityTypes().Where(e => typeof(ITenantOwned).IsAssignableFrom(e.ClrType)).ToList();

        Assert.NotEmpty(entities);
        Assert.All(entities, e => Assert.NotNull(e.FindDeclaredQueryFilter(SignoraDbContext.TenantFilter)));
        Assert.NotNull(db.Model.FindEntityType(typeof(AuditLog))!.FindDeclaredQueryFilter(SignoraDbContext.TenantFilter));
    }

    [Fact]
    public void Every_table_outside_the_platform_list_is_tenant_owned()
    {
        using var db = postgres.CreateContext();

        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = entity.GetTableName()!;
            var hasOrganization = entity.FindProperty(nameof(ITenantOwned.OrganizationId)) is not null;
            var tenantOwned = typeof(ITenantOwned).IsAssignableFrom(entity.ClrType);

            if (PlatformTables.Contains(table))
            {
                Assert.False(hasOrganization || tenantOwned, $"{table} is a platform table but has organization_id.");
            }
            else if (table == "audit_log")
            {
                // Nullable organization_id, its own filter (asserted above).
                Assert.True(hasOrganization);
            }
            else
            {
                Assert.True(hasOrganization && tenantOwned, $"{table} needs organization_id and ITenantOwned.");
            }
        }
    }

    [Fact]
    public async Task Reads_see_only_the_current_tenant_and_nothing_without_one()
    {
        var (a, b) = await SeedTwoTenantsAsync();

        await using var asA = postgres.CreateContext(a.Organization.Id);
        await using var none = postgres.CreateContext();

        Assert.Equal([a.Membership.Id], await asA.Memberships.Where(m => m.Id == a.Membership.Id || m.Id == b.Membership.Id).Select(m => m.Id).ToListAsync(Ct));
        Assert.Null(await asA.Memberships.FindAsync([b.Membership.Id], Ct));
        Assert.Empty(await none.Memberships.Where(m => m.Id == a.Membership.Id || m.Id == b.Membership.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task Audit_rows_of_other_tenants_are_hidden_and_platform_rows_need_a_platform_admin()
    {
        var (a, b) = await SeedTwoTenantsAsync();
        var platform = new AuditLog { ActorType = ActorType.System, Action = "release.published" };
        await using (var db = postgres.CreateContext(a.Organization.Id))
        {
            db.AuditLog.Add(new AuditLog { OrganizationId = a.Organization.Id, ActorType = ActorType.System, Action = "test.a" });
            db.AuditLog.Add(platform);
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = postgres.CreateContext(b.Organization.Id))
        {
            db.AuditLog.Add(new AuditLog { OrganizationId = b.Organization.Id, ActorType = ActorType.System, Action = "test.b" });
            await db.SaveChangesAsync(Ct);
        }

        await using var member = postgres.CreateContext(a.Organization.Id);
        await using var admin = postgres.CreateContext(a.Organization.Id, isPlatformAdmin: true);
        await using var none = postgres.CreateContext();

        var seenByMember = await member.AuditLog.Select(x => x.OrganizationId).Distinct().ToListAsync(Ct);
        Assert.Equal([a.Organization.Id], seenByMember.Cast<Guid>());
        Assert.True(await admin.AuditLog.AnyAsync(x => x.Id == platform.Id, Ct));
        Assert.False(await admin.AuditLog.AnyAsync(x => x.OrganizationId == b.Organization.Id, Ct));
        // NULL == NULL must not let a context without a tenant see platform rows.
        Assert.False(await none.AuditLog.AnyAsync(x => x.Id == platform.Id, Ct));
    }

    [Fact]
    public async Task An_audit_entry_for_another_organization_throws()
    {
        var (a, b) = await SeedTwoTenantsAsync();
        await using var db = postgres.CreateContext(a.Organization.Id);
        db.AuditLog.Add(new AuditLog { OrganizationId = b.Organization.Id, ActorType = ActorType.System, Action = "test.foreign" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task New_rows_are_stamped_with_the_current_tenant()
    {
        var (a, _) = await SeedTwoTenantsAsync();
        var user = await SeedUserAsync();
        var membership = new Membership { UserId = user.Id, Role = Role.Viewer };

        await using var db = postgres.CreateContext(a.Organization.Id);
        db.Memberships.Add(membership);
        await db.SaveChangesAsync(Ct);

        Assert.Equal(a.Organization.Id, membership.OrganizationId);
    }

    [Fact]
    public async Task Writing_another_tenants_row_throws()
    {
        var (a, b) = await SeedTwoTenantsAsync();
        var user = await SeedUserAsync();

        // Add for another organization.
        await using (var db = postgres.CreateContext(a.Organization.Id))
        {
            db.Memberships.Add(new Membership { OrganizationId = b.Organization.Id, UserId = user.Id, Role = Role.Viewer });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        }

        // Update or delete a row that reached the context without a query.
        await using (var db = postgres.CreateContext(a.Organization.Id))
        {
            var foreign = new Membership { Id = b.Membership.Id, OrganizationId = b.Organization.Id, UserId = b.Membership.UserId, Role = Role.Owner };
            db.Memberships.Update(foreign);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
            db.ChangeTracker.Clear();
            db.Memberships.Remove(foreign);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        }

        // Move an own row to another organization.
        await using (var db = postgres.CreateContext(a.Organization.Id))
        {
            var own = await db.Memberships.SingleAsync(m => m.Id == a.Membership.Id, Ct);
            own.OrganizationId = b.Organization.Id;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        }

        await using var check = postgres.CreateContext(b.Organization.Id);
        Assert.Equal(Role.Editor, (await check.Memberships.SingleAsync(m => m.Id == b.Membership.Id, Ct)).Role);
    }

    [Fact]
    public async Task Writing_a_tenant_owned_row_without_a_tenant_throws()
    {
        var (a, _) = await SeedTwoTenantsAsync();
        var user = await SeedUserAsync();
        await using var db = postgres.CreateContext();
        db.Memberships.Add(new Membership { OrganizationId = a.Organization.Id, UserId = user.Id, Role = Role.Viewer });

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public void The_tenant_of_a_unit_of_work_cannot_change()
    {
        var tenant = new TenantContext();
        tenant.Set(Guid.CreateVersion7());

        Assert.Throws<InvalidOperationException>(() => tenant.Set(Guid.CreateVersion7()));
        Assert.Throws<InvalidOperationException>(() => tenant.Set(tenant.OrganizationId!.Value, isPlatformAdmin: true));
    }

    [Fact]
    public async Task Current_organization_is_the_tenants_own_or_none()
    {
        var (a, _) = await SeedTwoTenantsAsync();
        await using var asA = postgres.CreateContext(a.Organization.Id);
        await using var none = postgres.CreateContext();

        Assert.Equal(a.Organization.Id, (await asA.CurrentOrganization.SingleAsync(Ct)).Id);
        Assert.Empty(await none.CurrentOrganization.ToListAsync(Ct));
    }

    /// <summary>database-schema.md §3, step 4.</summary>
    [Fact]
    public void IgnoreQueryFilters_is_used_only_under_Signora_Core_CrossTenant()
    {
        var root = RepositoryRoot();
        var allowed = Path.Combine(root, "packages", "shared", "Signora.Core", "CrossTenant") + Path.DirectorySeparatorChar;

        var offenders = SourceRoots
            .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(root, dir), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => !file.StartsWith(allowed, StringComparison.Ordinal))
            .Where(file => File.ReadAllText(file).Contains("IgnoreQueryFilters", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(root, file));

        Assert.Empty(offenders);
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Signora.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Signora.slnx not found above the test output.");
    }

    private async Task<AppUser> SeedUserAsync()
    {
        var user = new AppUser { Email = $"{Guid.CreateVersion7()}@example.com" };
        await using var db = postgres.CreateContext();
        db.Users.Add(user);
        await db.SaveChangesAsync(Ct);
        return user;
    }

    private async Task<(Tenant A, Tenant B)> SeedTwoTenantsAsync() =>
        (await SeedTenantAsync(Role.Owner), await SeedTenantAsync(Role.Editor));

    private async Task<Tenant> SeedTenantAsync(Role role)
    {
        var organization = new Organization { Name = $"Tenant {Guid.CreateVersion7()}"[..20] };
        var user = new AppUser { Email = $"{Guid.CreateVersion7()}@example.com" };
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

        return new Tenant(organization, membership);
    }

    private sealed record Tenant(Organization Organization, Membership Membership);
}
