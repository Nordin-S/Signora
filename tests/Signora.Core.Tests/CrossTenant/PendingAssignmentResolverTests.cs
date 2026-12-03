using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Playlists;
using Signora.Testing;

namespace Signora.Core.Tests.CrossTenant;

/// <summary>
/// The pending-assignment resolver (D26, infrastructure.md §4.2, database-schema.md §2.6.1) against
/// PostgreSQL: what it assigns, what it leaves, and the races of its locking. Each test has a
/// database of its own, because the resolver scans every organization.
/// </summary>
public sealed class PendingAssignmentResolverTests(PostgresFixture postgres) : IAsyncLifetime
{
    private string _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await postgres.CreateDatabaseAsync();

    public ValueTask DisposeAsync()
    {
        // A database of its own means a pool of its own: give the connections back to the shared container.
        using var connection = new NpgsqlConnection(_database);
        NpgsqlConnection.ClearPool(connection);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Ready_renditions_assign_the_deployment_and_delete_the_pending_row()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 90);
        var (deployment, checksums) = await DeploymentAsync(org, items: 2);
        await RotatedAsync(org, checksums, 90, RotationStatus.Ready);
        await PendingAsync(org, device, deployment);

        var outcome = await Resolver().ResolveAsync(org, device.Id, Ct);

        Assert.Equal(PendingResolution.Assigned, outcome);
        await using var db = Context(org);
        Assert.Empty(await db.DevicePendingAssignments.ToListAsync(Ct));
        var row = await db.DeviceDeployments.SingleAsync(Ct);
        Assert.Equal((device.Id, deployment.Id, DeviceDeploymentStatus.Pending, (DateTimeOffset?)null), (row.DeviceId, row.DeploymentId, row.Status, row.SupersededAt));
        var manifest = await db.DeploymentManifests.SingleAsync(m => m.Id == row.ManifestId, Ct);
        Assert.Contains("\"rotation\":90", manifest.ManifestJson);
    }

    [Fact]
    public async Task A_deploy_supersedes_the_open_row_and_records_who_assigned()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 90);
        var (oldDeployment, oldChecksums) = await DeploymentAsync(org);
        await RotatedAsync(org, oldChecksums, 90, RotationStatus.Ready);
        await PendingAsync(org, device, oldDeployment);
        await Resolver().ResolveAsync(org, device.Id, Ct);
        var (deployment, checksums) = await DeploymentAsync(org);
        await RotatedAsync(org, checksums, 90, RotationStatus.Ready);
        var user = new AppUser { Email = Seed.UniqueEmail() };
        await using (var users = Context())
        {
            users.Users.Add(user);
            await users.SaveChangesAsync(Ct);
        }

        await PendingAsync(org, device, deployment, assignedBy: user.Id);

        Assert.Equal(PendingResolution.Assigned, await Resolver().ResolveAsync(org, device.Id, Ct));

        await using var db = Context(org);
        var rows = await db.DeviceDeployments.OrderBy(d => d.AssignedAt).ToListAsync(Ct);
        Assert.Equal(2, rows.Count);
        Assert.NotNull(rows[0].SupersededAt);
        Assert.Equal((deployment.Id, (DateTimeOffset?)null, user.Id), (rows[1].DeploymentId, rows[1].SupersededAt, rows[1].AssignedBy));
    }

    [Fact]
    public async Task A_failed_rendition_fails_the_pending_row_and_leaves_the_open_row()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 90);
        var (open, openChecksums) = await DeploymentAsync(org);
        await RotatedAsync(org, openChecksums, 90, RotationStatus.Ready);
        await PendingAsync(org, device, open);
        await Resolver().ResolveAsync(org, device.Id, Ct);
        var (deployment, checksums) = await DeploymentAsync(org, items: 2);
        await RotatedAsync(org, [checksums[0]], 90, RotationStatus.Ready);
        await RotatedAsync(org, [checksums[1]], 90, RotationStatus.Failed);
        await PendingAsync(org, device, deployment);

        var outcome = await Resolver().ResolveAsync(org, device.Id, Ct);

        Assert.Equal(PendingResolution.Failed, outcome);
        await using var db = Context(org);
        var pending = await db.DevicePendingAssignments.SingleAsync(Ct);
        Assert.Equal((PendingAssignmentStatus.Failed, "rendition_failed"), (pending.Status, pending.ErrorCode));
        var current = await db.DeviceDeployments.SingleAsync(Ct);
        Assert.Equal((open.Id, (DateTimeOffset?)null), (current.DeploymentId, current.SupersededAt));
    }

    [Fact]
    public async Task Renditions_still_being_made_leave_the_row_preparing()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 270);
        var (deployment, checksums) = await DeploymentAsync(org, items: 2);
        await RotatedAsync(org, [checksums[0]], 270, RotationStatus.Ready);
        await RotatedAsync(org, [checksums[1]], 270, RotationStatus.Processing);
        await PendingAsync(org, device, deployment);

        Assert.Equal(PendingResolution.Waiting, await Resolver().ResolveAsync(org, device.Id, Ct));

        await using var db = Context(org);
        Assert.Equal(PendingAssignmentStatus.Preparing, (await db.DevicePendingAssignments.SingleAsync(Ct)).Status);
        Assert.Empty(await db.DeviceDeployments.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_failed_row_whose_rendition_was_queued_again_goes_back_to_preparing_and_then_assigns()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 90);
        var (deployment, checksums) = await DeploymentAsync(org);
        await RotatedAsync(org, checksums, 90, RotationStatus.Failed);
        await PendingAsync(org, device, deployment);
        Assert.Equal(PendingResolution.Failed, await Resolver().ResolveAsync(org, device.Id, Ct));

        // A new cause (a reprocess, a redeploy) queues the rendition again.
        await using (var db = Context(org))
        {
            Assert.Equal(1, await RotationQueueing.QueueAsync(db, checksums[0], [90], Ct));
        }

        Assert.Equal(PendingResolution.Waiting, await Resolver().ResolveAsync(org, device.Id, Ct));
        await using (var db = Context(org))
        {
            var pending = await db.DevicePendingAssignments.SingleAsync(Ct);
            Assert.Equal((PendingAssignmentStatus.Preparing, (string?)null), (pending.Status, pending.ErrorCode));
            await db.RotatedRenditions.ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, RotationStatus.Ready)
                    .SetProperty(r => r.StorageKey, "k").SetProperty(r => r.ChecksumSha256, Seed.Checksum()).SetProperty(r => r.SizeBytes, 10L),
                Ct);
        }

        Assert.Equal(PendingResolution.Assigned, await Resolver().ResolveAsync(org, device.Id, Ct));
    }

    [Fact]
    public async Task A_rendition_row_that_does_not_exist_is_queued()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 180);
        var (deployment, checksums) = await DeploymentAsync(org);
        await PendingAsync(org, device, deployment);

        Assert.Equal(PendingResolution.Waiting, await Resolver().ResolveAsync(org, device.Id, Ct));

        await using var db = Context(org);
        var row = await db.RotatedRenditions.SingleAsync(Ct);
        Assert.Equal((checksums[0], (short)180, RotationStatus.Queued), (row.BaseChecksum, row.Rotation, row.Status));
    }

    [Fact]
    public async Task A_display_change_repoints_the_open_row_and_one_that_changes_nothing_leaves_it()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 0);
        var (deployment, checksums) = await DeploymentAsync(org);
        await RotatedAsync(org, checksums, 90, RotationStatus.Ready);
        await PendingAsync(org, device, deployment);
        await Resolver().ResolveAsync(org, device.Id, Ct);
        await using (var db = Context(org))
        {
            await db.DeviceDeployments.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeviceDeploymentStatus.Active), Ct);
            await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Rotation, (short)90), Ct);
        }

        await PendingAsync(org, device, deployment);
        Assert.Equal(PendingResolution.Assigned, await Resolver().ResolveAsync(org, device.Id, Ct));

        await using (var db = Context(org))
        {
            var row = await db.DeviceDeployments.SingleAsync(Ct);
            Assert.Equal((DeviceDeploymentStatus.Pending, 2), (row.Status, await db.DeploymentManifests.CountAsync(Ct)));
            Assert.Contains("\"rotation\":90", (await db.DeploymentManifests.SingleAsync(m => m.Id == row.ManifestId, Ct)).ManifestJson);
            Assert.Empty(await db.DevicePendingAssignments.ToListAsync(Ct));
            await db.DeviceDeployments.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeviceDeploymentStatus.Active), Ct);
        }

        // The same display again: the same bytes, so nothing changes.
        await PendingAsync(org, device, deployment);
        Assert.Equal(PendingResolution.Unchanged, await Resolver().ResolveAsync(org, device.Id, Ct));
        await using (var db = Context(org))
        {
            Assert.Equal(DeviceDeploymentStatus.Active, (await db.DeviceDeployments.SingleAsync(Ct)).Status);
            Assert.Empty(await db.DevicePendingAssignments.ToListAsync(Ct));
        }
    }

    [Fact]
    public async Task Devices_with_the_same_display_share_one_manifest_row()
    {
        var org = await OrganizationAsync();
        var (deployment, checksums) = await DeploymentAsync(org);
        await RotatedAsync(org, checksums, 90, RotationStatus.Ready);
        var devices = new[] { await DeviceAsync(org, 90), await DeviceAsync(org, 90) };
        foreach (var device in devices)
        {
            await PendingAsync(org, device, deployment);
        }

        await Resolver().ResolveAllAsync(Ct);

        await using var db = Context(org);
        Assert.Equal(2, await db.DeviceDeployments.CountAsync(Ct));
        Assert.Equal(1, await db.DeploymentManifests.CountAsync(Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_revoked_or_not_activated_device_is_skipped_and_its_row_deleted(bool revoked)
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 90, revoked: revoked, activated: revoked);
        var (deployment, checksums) = await DeploymentAsync(org);
        await RotatedAsync(org, checksums, 90, RotationStatus.Ready);
        await PendingAsync(org, device, deployment);

        Assert.Equal(PendingResolution.Skipped, await Resolver().ResolveAsync(org, device.Id, Ct));

        await using var db = Context(org);
        Assert.Empty(await db.DevicePendingAssignments.ToListAsync(Ct));
        Assert.Empty(await db.DeviceDeployments.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_newer_assignment_that_replaces_the_row_mid_resolve_is_resolved_not_deleted()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 90);
        var (older, olderChecksums) = await DeploymentAsync(org);
        await RotatedAsync(org, olderChecksums, 90, RotationStatus.Ready);
        await PendingAsync(org, device, older);
        var (newer, _) = await DeploymentAsync(org);

        // A deploy in flight: it holds the device (its first lock) and replaces the row, as step 3 does.
        await using var other = new NpgsqlConnection(_database);
        await other.OpenAsync(Ct);
        await using var deploy = await other.BeginTransactionAsync(Ct);
        await ExecuteAsync(other, deploy, "SELECT id FROM device WHERE id = @d FOR UPDATE", ("d", device.Id));
        var resolving = Task.Run(() => Resolver().ResolveAsync(org, device.Id, Ct), Ct);
        await WaitUntilBlockedAsync();
        await ExecuteAsync(other, deploy, "DELETE FROM device_pending_assignment WHERE device_id = @d", ("d", device.Id));
        await ExecuteAsync(
            other,
            deploy,
            "INSERT INTO device_pending_assignment (device_id, organization_id, deployment_id) VALUES (@d, @o, @n)",
            ("d", device.Id),
            ("o", org),
            ("n", newer.Id));
        await deploy.CommitAsync(Ct);

        // The newer assignment is the one resolved: it has no renditions yet, so it waits, and the
        // older deployment is never assigned.
        Assert.Equal(PendingResolution.Waiting, await resolving);
        await using var db = Context(org);
        Assert.Equal(newer.Id, (await db.DevicePendingAssignments.SingleAsync(Ct)).DeploymentId);
        Assert.Empty(await db.DeviceDeployments.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_device_revoked_mid_resolve_is_not_assigned()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 90);
        var (deployment, checksums) = await DeploymentAsync(org);
        await RotatedAsync(org, checksums, 90, RotationStatus.Ready);
        await PendingAsync(org, device, deployment);

        // A revocation in flight: the device is locked, revoked and its row deleted (database-schema.md §2.2).
        await using var other = new NpgsqlConnection(_database);
        await other.OpenAsync(Ct);
        await using var revoke = await other.BeginTransactionAsync(Ct);
        await ExecuteAsync(other, revoke, "SELECT id FROM device WHERE id = @d FOR UPDATE", ("d", device.Id));
        var resolving = Task.Run(() => Resolver().ResolveAsync(org, device.Id, Ct), Ct);
        await WaitUntilBlockedAsync();
        await ExecuteAsync(other, revoke, "UPDATE device SET revoked_at = now() WHERE id = @d", ("d", device.Id));
        await ExecuteAsync(other, revoke, "DELETE FROM device_pending_assignment WHERE device_id = @d", ("d", device.Id));
        await revoke.CommitAsync(Ct);

        Assert.NotEqual(PendingResolution.Assigned, await resolving);
        await using var db = Context(org);
        Assert.Empty(await db.DeviceDeployments.ToListAsync(Ct));
        Assert.Empty(await db.DevicePendingAssignments.ToListAsync(Ct));
    }

    [Fact]
    public async Task Two_resolvers_assign_once()
    {
        var org = await OrganizationAsync();
        var device = await DeviceAsync(org, 90);
        var (deployment, checksums) = await DeploymentAsync(org);
        await RotatedAsync(org, checksums, 90, RotationStatus.Ready);
        await PendingAsync(org, device, deployment);

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Resolver().ResolveAsync(org, device.Id, Ct), Ct)));

        Assert.Equal(1, outcomes.Count(o => o == PendingResolution.Assigned));
        Assert.All(outcomes.Where(o => o != PendingResolution.Assigned), o => Assert.Equal(PendingResolution.Gone, o));
        await using var db = Context(org);
        Assert.Single(await db.DeviceDeployments.ToListAsync(Ct));
        Assert.Empty(await db.DevicePendingAssignments.ToListAsync(Ct));
    }

    [Fact]
    public async Task One_row_that_cannot_be_resolved_does_not_stop_the_others()
    {
        var first = await OrganizationAsync();
        var firstDevice = await DeviceAsync(first, 90);
        var (broken, firstChecksums) = await DeploymentAsync(first);
        await RotatedAsync(first, firstChecksums, 90, RotationStatus.Ready);
        await PendingAsync(first, firstDevice, broken);
        // A snapshot the resolver cannot read.
        await using (var owner = new NpgsqlConnection(Owner()))
        {
            await owner.OpenAsync(Ct);
            await ExecuteAsync(owner, null, "UPDATE deployment SET snapshot = '[]' WHERE id = @d", ("d", broken.Id));
        }

        var second = await OrganizationAsync();
        var secondDevice = await DeviceAsync(second, 90);
        var (deployment, checksums) = await DeploymentAsync(second);
        await RotatedAsync(second, checksums, 90, RotationStatus.Ready);
        await PendingAsync(second, secondDevice, deployment);

        await Resolver().ResolveAllAsync(Ct);

        await using var db = Context(second);
        Assert.Single(await db.DeviceDeployments.ToListAsync(Ct));
        // The broken row is shown as failed, once; a pass after that leaves it alone.
        await Resolver().ResolveAllAsync(Ct);
        await using var other = Context(first);
        var pending = await other.DevicePendingAssignments.SingleAsync(Ct);
        Assert.Equal((PendingAssignmentStatus.Failed, "internal_error"), (pending.Status, pending.ErrorCode));
    }

    // ---- Setup

    private PendingAssignmentResolver Resolver() => Resolver(_database);

    internal static PendingAssignmentResolver Resolver(string connectionString)
    {
        var options = new DbContextOptionsBuilder<SignoraDbContext>();
        DatabaseSetup.Configure(options, connectionString, new TimestampInterceptor(TimeProvider.System));
        return new PendingAssignmentResolver(options.Options, TimeProvider.System, NullLogger<PendingAssignmentResolver>.Instance);
    }

    private SignoraDbContext Context(Guid? organizationId = null) => PostgresFixture.CreateContext(_database, organizationId);

    private string Database() => new NpgsqlConnectionStringBuilder(_database).Database!;

    private string Owner() => new NpgsqlConnectionStringBuilder(postgres.OwnerConnectionString) { Database = Database() }.ConnectionString;

    private Task<Guid> OrganizationAsync() => OrganizationAsync(_database);

    internal static async Task<Guid> OrganizationAsync(string connectionString)
    {
        var organization = new Organization { Name = "Tenant " + Guid.CreateVersion7().ToString()[..8] };
        await using var db = PostgresFixture.CreateContext(connectionString, null);
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        return organization.Id;
    }

    private Task<Device> DeviceAsync(Guid organizationId, short rotation, bool revoked = false, bool activated = true) =>
        DeviceAsync(_database, organizationId, rotation, revoked, activated);

    internal static async Task<Device> DeviceAsync(string connectionString, Guid organizationId, short rotation, bool revoked = false, bool activated = true)
    {
        var (device, credential) = Seed.PairedDevice();
        device.Rotation = rotation;
        device.ActivatedAt = activated ? DateTimeOffset.UtcNow : null;
        device.RevokedAt = revoked ? DateTimeOffset.UtcNow : null;
        await using var db = PostgresFixture.CreateContext(connectionString, organizationId);
        db.AddRange(device, credential);
        await db.SaveChangesAsync(Ct);
        return device;
    }

    private Task<(Deployment Deployment, string[] Checksums)> DeploymentAsync(Guid organizationId, int items = 1) =>
        DeploymentAsync(_database, organizationId, items);

    /// <summary>A deployment of a new campaign whose snapshot has <paramref name="items"/> image items.</summary>
    internal static async Task<(Deployment Deployment, string[] Checksums)> DeploymentAsync(
        string connectionString, Guid organizationId, int items = 1, string[]? checksums = null)
    {
        checksums ??= [.. Enumerable.Range(0, items).Select(_ => Seed.Checksum())];
        var snapshot = new DeploymentSnapshot(
            new SnapshotDefaults(Fit.Contain, "#000000"),
            null,
            [.. checksums.Select(c => new SnapshotItem(
                Guid.CreateVersion7(),
                Guid.CreateVersion7(),
                "image",
                new SnapshotAsset(c, "image/jpeg", 1000, 1920, 1080, null, "image_1080p"),
                10,
                null,
                null))]);
        var playlist = new Playlist { Name = "Playlist" };
        await using var db = PostgresFixture.CreateContext(connectionString, organizationId);
        db.Playlists.Add(playlist);
        var campaign = new Campaign { Name = "Campaign", PlaylistId = playlist.Id };
        db.Campaigns.Add(campaign);
        var deployment = new Deployment
        {
            CampaignId = campaign.Id,
            Version = 1,
            PlaylistId = playlist.Id,
            Snapshot = snapshot.ToJson(),
            TargetDeviceIds = [],
            ItemCount = items,
        };
        db.Deployments.Add(deployment);
        await db.SaveChangesAsync(Ct);
        return (deployment, checksums);
    }

    private Task RotatedAsync(Guid organizationId, string[] checksums, short rotation, RotationStatus status) =>
        RotatedAsync(_database, organizationId, checksums, rotation, status);

    internal static async Task RotatedAsync(string connectionString, Guid organizationId, string[] checksums, short rotation, RotationStatus status)
    {
        await using var db = PostgresFixture.CreateContext(connectionString, organizationId);
        foreach (var checksum in checksums)
        {
            var ready = status == RotationStatus.Ready;
            db.RotatedRenditions.Add(new RotatedRendition
            {
                BaseChecksum = checksum,
                Rotation = rotation,
                Status = status,
                ClaimedAt = status == RotationStatus.Processing ? DateTimeOffset.UtcNow : null,
                StorageKey = ready ? "renditions/x" : null,
                ChecksumSha256 = ready ? Seed.Checksum() : null,
                SizeBytes = ready ? 1234 : null,
                Width = ready ? 1080 : null,
                Height = ready ? 1920 : null,
                FailureCode = status == RotationStatus.Failed ? "corrupt" : null,
            });
        }

        await db.SaveChangesAsync(Ct);
    }

    private Task PendingAsync(Guid organizationId, Device device, Deployment deployment, Guid? assignedBy = null) =>
        PendingAsync(_database, organizationId, device, deployment, assignedBy);

    internal static async Task PendingAsync(string connectionString, Guid organizationId, Device device, Deployment deployment, Guid? assignedBy = null)
    {
        await using var db = PostgresFixture.CreateContext(connectionString, organizationId);
        await db.DevicePendingAssignments.Where(p => p.DeviceId == device.Id).ExecuteDeleteAsync(Ct);
        db.DevicePendingAssignments.Add(new DevicePendingAssignment { DeviceId = device.Id, DeploymentId = deployment.Id, AssignedBy = assignedBy });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Waits until a session of this database waits for a lock: the resolver, behind the in-flight transaction.</summary>
    private async Task WaitUntilBlockedAsync()
    {
        await using var connection = new NpgsqlConnection(_database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((long)(await command.ExecuteScalarAsync(Ct))! == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The resolver never waited for the device lock.");
            await Task.Delay(50, Ct);
        }
    }
}
