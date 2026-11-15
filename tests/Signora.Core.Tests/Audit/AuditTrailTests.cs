using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Audit;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Core.Tests.Audit;

public sealed class AuditTrailTests(PostgresFixture postgres)
{
    private static readonly Guid OwnerId = Guid.CreateVersion7();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rolled_back_transaction_leaves_no_audit_row()
    {
        var organization = await SeedOrganizationAsync("Rollback AB");
        await using var db = postgres.CreateContext();
        var audit = Trail(db, organization.Id);

        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var loaded = await db.Organizations.SingleAsync(o => o.Id == organization.Id, Ct);
            loaded.Name = "Rollback AB (renamed)";
            audit.Record("organization.updated", loaded);
            await db.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct);
        }

        await using var check = postgres.CreateContext(organization.Id);
        Assert.False(await check.AuditLog.AnyAsync(a => a.TargetId == organization.Id, Ct));
        Assert.Equal("Rollback AB", (await check.Organizations.SingleAsync(o => o.Id == organization.Id, Ct)).Name);
    }

    [Fact]
    public async Task A_failed_save_writes_neither_the_change_nor_the_audit_row()
    {
        var organization = await SeedOrganizationAsync("Failing AB");
        await using var db = postgres.CreateContext();
        var loaded = await db.Organizations.SingleAsync(o => o.Id == organization.Id, Ct);
        loaded.Name = new string('x', 201); // organization_name_check
        Trail(db, organization.Id).Record("organization.updated", loaded);

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));

        await using var check = postgres.CreateContext(organization.Id);
        Assert.False(await check.AuditLog.AnyAsync(a => a.TargetId == organization.Id, Ct));
    }

    [Fact]
    public async Task Changed_fields_are_recorded_with_old_and_new_values()
    {
        var organization = await SeedOrganizationAsync("Changes AB");
        await using var db = postgres.CreateContext();
        var loaded = await db.Organizations.SingleAsync(o => o.Id == organization.Id, Ct);
        loaded.Name = "Changes AB 2";
        loaded.DefaultFit = Fit.Cover;
        var row = Trail(db, organization.Id).Record("organization.updated", loaded);
        await db.SaveChangesAsync(Ct);

        await using var check = postgres.CreateContext(organization.Id);
        var stored = await check.AuditLog.SingleAsync(a => a.Id == row.Id, Ct);
        using var details = JsonDocument.Parse(stored.Details);
        var changes = details.RootElement.GetProperty("changes");
        Assert.Equal("organization", stored.TargetType);
        Assert.Equal(organization.Id, stored.TargetId);
        Assert.Equal("Changes AB", changes.GetProperty("name").GetProperty("old").GetString());
        Assert.Equal("Changes AB 2", changes.GetProperty("name").GetProperty("new").GetString());
        Assert.Equal("contain", changes.GetProperty("defaultFit").GetProperty("old").GetString());
        Assert.Equal("cover", changes.GetProperty("defaultFit").GetProperty("new").GetString());
        // Only what someone changed: no row version, no timestamps.
        Assert.Equal(["name", "defaultFit"], changes.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task An_entity_attached_with_update_records_no_unchanged_fields()
    {
        var organization = await SeedOrganizationAsync("Attached AB");
        await using var db = postgres.CreateContext();
        var detached = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == organization.Id, Ct);
        db.Organizations.Update(detached); // every property IsModified, old == new

        var row = Trail(db, organization.Id).Record("organization.updated", detached);

        Assert.Equal("{}", row.Details);
    }

    [Fact]
    public void Detail_keys_are_camel_cased_and_ip_addresses_are_strings()
    {
        using var db = postgres.CreateContext();

        var row = Trail(db, null).Record("device.updated", details: new Dictionary<string, object?>
        {
            ["Reason"] = "moved",
            ["lastIp"] = IPAddress.Parse("2001:db8::7"),
        });

        Assert.Equal("""{"reason":"moved","lastIp":"2001:db8::7"}""", row.Details);
    }

    [Fact]
    public async Task The_actor_is_recorded()
    {
        var organization = await SeedOrganizationAsync("Actor AB");
        var actor = new AuditActor(ActorType.User, organization.Id, OwnerId, null, IPAddress.Parse("203.0.113.7"), "Firefox/150");
        await using var db = postgres.CreateContext();
        var row = new AuditTrail(db, new FixedActor(actor)).Record(
            "member.removed", "membership", Guid.CreateVersion7(), new Dictionary<string, object?> { ["role"] = Role.Editor });
        await db.SaveChangesAsync(Ct);

        await using var check = postgres.CreateContext(organization.Id);
        var stored = await check.AuditLog.SingleAsync(a => a.Id == row.Id, Ct);
        Assert.Equal(ActorType.User, stored.ActorType);
        Assert.Equal(organization.Id, stored.OrganizationId);
        Assert.Equal(OwnerId, stored.ActorUserId);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), stored.Ip);
        Assert.Equal("Firefox/150", stored.UserAgent);
        Assert.Equal("""{"role":"editor"}""", stored.Details.Replace(" ", "", StringComparison.Ordinal));
        Assert.NotEqual(default, stored.OccurredAt);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("accessToken")]
    [InlineData("clientSecret")]
    [InlineData("password")]
    [InlineData("pairingCode")]
    [InlineData("CODE")]
    [InlineData("claimUrl")]
    public void Secret_looking_detail_keys_are_rejected(string key)
    {
        using var db = postgres.CreateContext();
        var audit = Trail(db, null);

        Assert.Throws<ArgumentException>(() =>
            audit.Record("device.claimed", details: new Dictionary<string, object?> { [key] = "x" }));
        Assert.Throws<ArgumentException>(() =>
            audit.Record("device.claimed", details: new Dictionary<string, object?> { ["device"] = new Dictionary<string, object?> { [key] = "x" } }));
        Assert.Throws<ArgumentException>(() =>
            audit.Record("device.claimed", details: new Dictionary<string, object?> { ["devices"] = new[] { new Dictionary<string, object?> { [key] = "x" } } }));
        Assert.Empty(db.ChangeTracker.Entries<AuditLog>());
    }

    [Theory]
    [InlineData("deviceIds")]
    [InlineData("name")]
    [InlineData("role")]
    public void Ordinary_detail_keys_are_accepted(string key)
    {
        Assert.False(AuditTrail.IsSecretLike(key));
    }

    [Theory]
    [InlineData("")]
    [InlineData("revoked")]
    [InlineData("Device.Revoked")]
    [InlineData("device revoked")]
    public void Actions_must_look_like_the_catalog(string action)
    {
        using var db = postgres.CreateContext();

        Assert.Throws<ArgumentException>(() => Trail(db, null).Record(action));
    }

    [Fact]
    public void The_changes_key_is_reserved_for_tracked_changes()
    {
        using var db = postgres.CreateContext();
        var organization = new Organization { Name = "Reserved AB" };
        db.Organizations.Attach(organization);
        organization.Name = "Reserved AB 2";

        Assert.Throws<ArgumentException>(() => Trail(db, null).Record(
            "organization.updated", organization, new Dictionary<string, object?> { ["changes"] = "mine" }));
    }

    private static AuditTrail Trail(SignoraDbContext db, Guid? organizationId) =>
        new(db, new FixedActor(new AuditActor(ActorType.User, organizationId, OwnerId)));

    private async Task<Organization> SeedOrganizationAsync(string name)
    {
        var organization = new Organization { Name = name };
        await using var db = postgres.CreateContext();
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        return organization;
    }

    private sealed class FixedActor(AuditActor actor) : IAuditActorSource
    {
        public AuditActor Current => actor;
    }
}
