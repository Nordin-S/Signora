using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Core.Audit;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Core.Tests.Database;

/// <summary>The first migration and the conventions of database-schema.md §1, against PostgreSQL 18.</summary>
public sealed class SchemaTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrations_are_applied_and_match_the_model()
    {
        await using var db = postgres.CreateContext();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        // Fails when the model changed without a new migration.
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task App_role_can_insert_and_read_audit_log_but_not_change_it()
    {
        // A platform row (no organization), read back as a platform admin.
        await using var db = postgres.CreateContext(Guid.CreateVersion7(), isPlatformAdmin: true);
        var entry = new AuditLog { ActorType = ActorType.System, Action = "test.appended" };
        db.AuditLog.Add(entry);
        await db.SaveChangesAsync(Ct);

        Assert.True(await db.AuditLog.AnyAsync(a => a.Id == entry.Id, Ct));
        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            db.AuditLog.Where(a => a.Id == entry.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.Action, "test.changed"), Ct));
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            db.AuditLog.Where(a => a.Id == entry.Id).ExecuteDeleteAsync(Ct));
        var truncate = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("TRUNCATE audit_log", Ct));

        Assert.All([update, delete, truncate], e => Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState));
    }

    [Fact]
    public async Task App_role_cannot_change_the_schema()
    {
        await using var db = postgres.CreateContext();

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("CREATE TABLE intruder (id int)", Ct));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task Keys_are_uuidv7_generated_by_the_app()
    {
        var organization = new Organization { Name = "Keys AB" };

        Assert.Equal(7, organization.Id.Version);

        await using var db = postgres.CreateContext();
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        var stored = await db.Database
            .SqlQuery<Guid>($"SELECT id AS \"Value\" FROM organization WHERE name = 'Keys AB'")
            .SingleAsync(Ct);

        Assert.Equal(organization.Id, stored);
    }

    [Fact]
    public async Task Timestamps_are_set_on_insert_and_updated_at_on_update()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var organization = new Organization { Name = "Clock AB" };
        await using (var db = postgres.CreateContext(time: clock))
        {
            db.Organizations.Add(organization);
            await db.SaveChangesAsync(Ct);
        }

        var inserted = clock.Now;
        clock.Now = inserted.AddMinutes(5);
        await using (var db = postgres.CreateContext(time: clock))
        {
            var loaded = await db.Organizations.SingleAsync(o => o.Id == organization.Id, Ct);
            loaded.Name = "Clock AB 2";
            await db.SaveChangesAsync(Ct);
        }

        await using var check = postgres.CreateContext();
        var stored = await check.Organizations.SingleAsync(o => o.Id == organization.Id, Ct);
        Assert.Equal(inserted, stored.CreatedAt);
        Assert.Equal(clock.Now, stored.UpdatedAt);
    }

    [Fact]
    public async Task Updating_a_detached_entity_keeps_created_at()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero));
        var organization = new Organization { Name = "Detached AB" };
        await using (var db = postgres.CreateContext(time: clock))
        {
            db.Organizations.Add(organization);
            await db.SaveChangesAsync(Ct);
        }

        var created = clock.Now;
        clock.Now = created.AddHours(1);
        await using (var db = postgres.CreateContext(time: clock))
        {
            var detached = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == organization.Id, Ct);
            detached.CreatedAt = default;
            detached.Name = "Detached AB 2";
            db.Organizations.Update(detached);
            await db.SaveChangesAsync(Ct);
        }

        await using var check = postgres.CreateContext();
        var stored = await check.Organizations.SingleAsync(o => o.Id == organization.Id, Ct);
        Assert.Equal("Detached AB 2", stored.Name);
        Assert.Equal(created, stored.CreatedAt);
        Assert.Equal(clock.Now, stored.UpdatedAt);
    }

    [Fact]
    public async Task Deleting_the_user_who_granted_a_role_keeps_the_membership()
    {
        var organization = new Organization { Name = "Grants AB" };
        var admin = new AppUser { Email = "granter@example.com" };
        var member = new AppUser { Email = "granted@example.com" };
        var membership = new Membership { OrganizationId = organization.Id, UserId = member.Id, Role = Role.Editor, CreatedBy = admin.Id };
        await using var db = postgres.CreateContext(organization.Id);
        db.AddRange(organization, admin, member, membership);
        await db.SaveChangesAsync(Ct);

        await db.Users.Where(u => u.Id == admin.Id).ExecuteDeleteAsync(Ct);

        var stored = await db.Memberships.AsNoTracking().SingleAsync(m => m.Id == membership.Id, Ct);
        Assert.Null(stored.CreatedBy);
    }

    [Fact]
    public async Task Concurrent_updates_are_detected_by_xmin()
    {
        var organization = new Organization { Name = "Race AB" };
        await using (var db = postgres.CreateContext())
        {
            db.Organizations.Add(organization);
            await db.SaveChangesAsync(Ct);
        }

        await using var first = postgres.CreateContext();
        await using var second = postgres.CreateContext();
        var a = await first.Organizations.SingleAsync(o => o.Id == organization.Id, Ct);
        var b = await second.Organizations.SingleAsync(o => o.Id == organization.Id, Ct);
        a.Name = "Race AB (first)";
        b.Name = "Race AB (second)";
        await first.SaveChangesAsync(Ct);

        Assert.NotEqual(0u, a.Version);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Enums_are_stored_as_lowercase_text_within_the_check()
    {
        var organization = new Organization { Name = "Roles AB", DefaultFit = Fit.Cover };
        var user = new AppUser { Email = "roles@example.com" };
        await using var db = postgres.CreateContext(organization.Id);
        db.AddRange(organization, user, new Membership { OrganizationId = organization.Id, UserId = user.Id, Role = Role.Administrator });
        await db.SaveChangesAsync(Ct);

        var role = await db.Database
            .SqlQuery<string>($"SELECT role AS \"Value\" FROM membership WHERE user_id = {user.Id}")
            .SingleAsync(Ct);
        var fit = await db.Database
            .SqlQuery<string>($"SELECT default_fit AS \"Value\" FROM organization WHERE id = {organization.Id}")
            .SingleAsync(Ct);

        Assert.Equal("administrator", role);
        Assert.Equal("cover", fit);
        Assert.Equal(Role.Administrator, (await db.Memberships.AsNoTracking().SingleAsync(m => m.UserId == user.Id, Ct)).Role);
    }

    [Fact]
    public async Task Email_is_unique_regardless_of_case()
    {
        await using var db = postgres.CreateContext();
        db.Users.Add(new AppUser { Email = "case@example.com" });
        await db.SaveChangesAsync(Ct);

        await using var other = postgres.CreateContext();
        other.Users.Add(new AppUser { Email = "CASE@example.com" });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync(Ct));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
