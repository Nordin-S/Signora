using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Core.Deployments;
using Signora.Core.Playlists;
using Signora.Testing;

namespace Signora.Core.Tests.Database;

/// <summary>The constraints of database-schema.md §2.5 (playlist) and §2.6.</summary>
public sealed class DeploymentSchemaTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Playlist_positions_can_be_rewritten_in_one_transaction()
    {
        var tenant = await postgres.TenantAsync();
        var (playlist, advertisement) = await postgres.PlaylistAsync(tenant.Organization.Id);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        PlaylistItem[] items = [.. Enumerable.Range(0, 3).Select(i => new PlaylistItem
        {
            PlaylistId = playlist.Id,
            AdvertisementId = advertisement.Id,
            Position = i,
        })];
        db.PlaylistItems.AddRange(items);
        await db.SaveChangesAsync(Ct);

        // Reversing the list passes through duplicates, which only a deferred constraint allows.
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            await db.Database.ExecuteSqlAsync($"UPDATE playlist_item SET position = 2 - position WHERE playlist_id = {playlist.Id}", Ct);
            await transaction.CommitAsync(Ct);
        }

        var positions = await db.PlaylistItems.AsNoTracking().Where(i => i.PlaylistId == playlist.Id)
            .OrderBy(i => i.Position).Select(i => i.Id).ToListAsync(Ct);
        Assert.Equal([items[2].Id, items[1].Id, items[0].Id], positions);
    }

    /// <summary>The PUT /playlists/{id} case: tracked entities change positions in one SaveChangesAsync.</summary>
    [Fact]
    public async Task Tracked_items_can_swap_positions_in_one_save()
    {
        var tenant = await postgres.TenantAsync();
        var (playlist, advertisement) = await postgres.PlaylistAsync(tenant.Organization.Id);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        PlaylistItem[] items = [.. Enumerable.Range(0, 3).Select(i => new PlaylistItem
        {
            PlaylistId = playlist.Id,
            AdvertisementId = advertisement.Id,
            Position = i,
        })];
        db.PlaylistItems.AddRange(items);
        await db.SaveChangesAsync(Ct);

        items[0].Position = 2;
        items[2].Position = 0;
        await db.SaveChangesAsync(Ct);

        await using var check = postgres.CreateContext(tenant.Organization.Id);
        var order = await check.PlaylistItems.AsNoTracking().Where(i => i.PlaylistId == playlist.Id)
            .OrderBy(i => i.Position).Select(i => i.Id).ToListAsync(Ct);
        Assert.Equal([items[2].Id, items[1].Id, items[0].Id], order);
    }

    [Fact]
    public async Task Two_items_cannot_share_a_position_at_commit()
    {
        var tenant = await postgres.TenantAsync();
        var (playlist, advertisement) = await postgres.PlaylistAsync(tenant.Organization.Id);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.PlaylistItems.AddRange(
            new PlaylistItem { PlaylistId = playlist.Id, AdvertisementId = advertisement.Id, Position = 0 },
            new PlaylistItem { PlaylistId = playlist.Id, AdvertisementId = advertisement.Id, Position = 0 });

        // The check runs at commit, so the error is not wrapped by EF's per-command handling.
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.SaveChangesAsync(Ct));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.Equal("playlist_item_position_key", error.ConstraintName);
    }

    [Fact]
    public async Task The_position_constraint_is_deferrable()
    {
        await using var db = postgres.CreateContext();

        var flags = await db.Database.SqlQuery<string>(
            $"""
            SELECT contype::text || condeferrable::text || condeferred::text AS "Value"
            FROM pg_constraint WHERE conname = 'playlist_item_position_key'
            """).SingleAsync(Ct);

        Assert.Equal("utruetrue", flags);
    }

    [Theory]
    [InlineData(-1, null, "playlist_item_position_check")]
    [InlineData(0, 0, "playlist_item_duration_seconds_override_check")]
    [InlineData(0, 3601, "playlist_item_duration_seconds_override_check")]
    public async Task Malformed_playlist_items_are_rejected(int position, int? durationOverride, string constraint)
    {
        var tenant = await postgres.TenantAsync();
        var (playlist, advertisement) = await postgres.PlaylistAsync(tenant.Organization.Id);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.PlaylistItems.Add(new PlaylistItem
        {
            PlaylistId = playlist.Id,
            AdvertisementId = advertisement.Id,
            Position = position,
            DurationSecondsOverride = durationOverride,
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.CheckViolation, constraint);
    }

    [Fact]
    public async Task Deleting_a_playlist_deletes_its_items_but_not_while_a_campaign_uses_it()
    {
        var tenant = await postgres.TenantAsync();
        var (playlist, advertisement) = await postgres.PlaylistAsync(tenant.Organization.Id);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        var item = new PlaylistItem { PlaylistId = playlist.Id, AdvertisementId = advertisement.Id, Position = 0 };
        var campaign = new Campaign { Name = "Spring", PlaylistId = playlist.Id };
        db.AddRange(item, campaign);
        await db.SaveChangesAsync(Ct);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Playlists.Where(p => p.Id == playlist.Id).ExecuteDeleteAsync(Ct));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal("campaign_playlist_id_fkey", error.ConstraintName);

        await db.Campaigns.Where(c => c.Id == campaign.Id).ExecuteDeleteAsync(Ct);
        await db.Playlists.Where(p => p.Id == playlist.Id).ExecuteDeleteAsync(Ct);
        Assert.False(await db.PlaylistItems.AnyAsync(i => i.Id == item.Id, Ct));
    }

    [Fact]
    public async Task An_advertisement_in_a_playlist_cannot_be_deleted()
    {
        var tenant = await postgres.TenantAsync();
        var (playlist, advertisement) = await postgres.PlaylistAsync(tenant.Organization.Id);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.PlaylistItems.Add(new PlaylistItem { PlaylistId = playlist.Id, AdvertisementId = advertisement.Id, Position = 0 });
        await db.SaveChangesAsync(Ct);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Advertisements.Where(a => a.Id == advertisement.Id).ExecuteDeleteAsync(Ct));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal("playlist_item_advertisement_id_fkey", error.ConstraintName);
    }

    /// <summary>Decision D10: a device is a target of at most one campaign.</summary>
    [Fact]
    public async Task A_device_is_the_target_of_at_most_one_campaign()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var first = await postgres.CampaignAsync(organizationId);
        var second = await postgres.CampaignAsync(organizationId);
        await using var db = postgres.CreateContext(organizationId);
        db.CampaignTargets.Add(new CampaignTarget { CampaignId = first.Id, DeviceId = device.Id });
        await db.SaveChangesAsync(Ct);

        db.CampaignTargets.Add(new CampaignTarget { CampaignId = second.Id, DeviceId = device.Id });

        await AssertViolatesAsync(db, PostgresErrorCodes.UniqueViolation, "campaign_target_device_key");
    }

    [Fact]
    public async Task Deleting_a_campaign_removes_its_targets()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var campaign = await postgres.CampaignAsync(organizationId);
        await using var db = postgres.CreateContext(organizationId);
        db.CampaignTargets.Add(new CampaignTarget { CampaignId = campaign.Id, DeviceId = device.Id });
        await db.SaveChangesAsync(Ct);

        await db.Campaigns.Where(c => c.Id == campaign.Id).ExecuteDeleteAsync(Ct);

        Assert.False(await db.CampaignTargets.AnyAsync(t => t.DeviceId == device.Id, Ct));
    }

    [Fact]
    public async Task A_campaign_has_one_deployment_per_version()
    {
        var tenant = await postgres.TenantAsync();
        var campaign = await postgres.CampaignAsync(tenant.Organization.Id);
        await postgres.DeploymentAsync(campaign, version: 1);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.Deployments.Add(new Deployment
        {
            CampaignId = campaign.Id,
            Version = 1,
            PlaylistId = campaign.PlaylistId,
            Snapshot = "{}",
            TargetDeviceIds = [],
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.UniqueViolation, "deployment_campaign_id_version_key");
    }

    [Fact]
    public async Task A_deployment_keeps_its_target_devices_and_snapshot()
    {
        var tenant = await postgres.TenantAsync();
        var campaign = await postgres.CampaignAsync(tenant.Organization.Id);
        var targets = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        var deployment = new Deployment
        {
            CampaignId = campaign.Id,
            Version = 1,
            PlaylistId = campaign.PlaylistId,
            Snapshot = """{"items":[{"position":0}]}""",
            TargetDeviceIds = targets,
            ItemCount = 1,
            TotalBytes = 5_000_000_000,
        };
        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            db.Deployments.Add(deployment);
            await db.SaveChangesAsync(Ct);
        }

        await using var check = postgres.CreateContext(tenant.Organization.Id);
        var read = await check.Deployments.AsNoTracking().SingleAsync(d => d.Id == deployment.Id, Ct);

        Assert.Equal(targets, read.TargetDeviceIds);
        Assert.Equal(5_000_000_000, read.TotalBytes);
        Assert.Contains("\"items\"", read.Snapshot, StringComparison.Ordinal);
    }

    /// <summary>§2.6.1: the manifest bytes are served as stored, so the column must not be jsonb.</summary>
    [Fact]
    public async Task Manifest_bytes_are_stored_exactly()
    {
        var tenant = await postgres.TenantAsync();
        var campaign = await postgres.CampaignAsync(tenant.Organization.Id);
        var (deployment, _) = await postgres.DeploymentAsync(campaign);
        const string json = """{"b":1,   "a":[2,1]}""";
        var manifest = new DeploymentManifest
        {
            DeploymentId = deployment.Id,
            ContentHash = Seed.Checksum(),
            ManifestJson = json,
        };
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.DeploymentManifests.Add(manifest);
        await db.SaveChangesAsync(Ct);

        var type = await db.Database.SqlQuery<string>(
            $"""
            SELECT data_type AS "Value" FROM information_schema.columns
            WHERE table_name = 'deployment_manifest' AND column_name = 'manifest_json'
            """).SingleAsync(Ct);
        var read = await db.DeploymentManifests.AsNoTracking().SingleAsync(m => m.Id == manifest.Id, Ct);

        Assert.Equal("text", type);
        Assert.Equal(json, read.ManifestJson);
    }

    [Fact]
    public async Task A_manifest_hash_must_be_lowercase_hex()
    {
        var tenant = await postgres.TenantAsync();
        var campaign = await postgres.CampaignAsync(tenant.Organization.Id);
        var (deployment, _) = await postgres.DeploymentAsync(campaign);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.DeploymentManifests.Add(new DeploymentManifest
        {
            DeploymentId = deployment.Id,
            ContentHash = Seed.Checksum().ToUpperInvariant(),
            ManifestJson = "{}",
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.CheckViolation, "deployment_manifest_content_hash_check");
    }

    [Fact]
    public async Task A_manifest_hash_is_unique_within_a_deployment()
    {
        var tenant = await postgres.TenantAsync();
        var campaign = await postgres.CampaignAsync(tenant.Organization.Id);
        var (deployment, manifest) = await postgres.DeploymentAsync(campaign);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.DeploymentManifests.Add(new DeploymentManifest
        {
            DeploymentId = deployment.Id,
            ContentHash = manifest.ContentHash,
            ManifestJson = manifest.ManifestJson,
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.UniqueViolation, "deployment_manifest_deployment_id_content_hash_key");
    }

    [Fact]
    public async Task A_device_has_one_open_deployment_and_any_number_of_superseded_ones()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var campaign = await postgres.CampaignAsync(organizationId);
        var (deployment, manifest) = await postgres.DeploymentAsync(campaign);
        await using var db = postgres.CreateContext(organizationId);

        DeviceDeployment Assignment(DateTimeOffset? supersededAt = null) => new()
        {
            DeviceId = device.Id,
            DeploymentId = deployment.Id,
            ManifestId = manifest.Id,
            SupersededAt = supersededAt,
        };

        // History is unlimited; the open row is one.
        db.DeviceDeployments.AddRange(Assignment(DateTimeOffset.UtcNow), Assignment(DateTimeOffset.UtcNow));
        var open = Assignment();
        db.DeviceDeployments.Add(open);
        await db.SaveChangesAsync(Ct);
        Assert.Equal(DeviceDeploymentStatus.Pending, open.Status);

        db.DeviceDeployments.Add(Assignment());
        await AssertViolatesAsync(db, PostgresErrorCodes.UniqueViolation, "device_deployment_open_key");
    }

    [Fact]
    public async Task Superseding_the_open_deployment_frees_the_slot()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var campaign = await postgres.CampaignAsync(organizationId);
        var (deployment, manifest) = await postgres.DeploymentAsync(campaign);
        await using var db = postgres.CreateContext(organizationId);
        var first = new DeviceDeployment { DeviceId = device.Id, DeploymentId = deployment.Id, ManifestId = manifest.Id };
        db.DeviceDeployments.Add(first);
        await db.SaveChangesAsync(Ct);

        first.SupersededAt = DateTimeOffset.UtcNow;
        db.DeviceDeployments.Add(new DeviceDeployment { DeviceId = device.Id, DeploymentId = deployment.Id, ManifestId = manifest.Id });
        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, await db.DeviceDeployments.CountAsync(d => d.DeviceId == device.Id, Ct));
    }

    [Fact]
    public async Task Device_deployment_status_is_stored_as_its_snake_case_name_and_checked()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var campaign = await postgres.CampaignAsync(organizationId);
        var (deployment, manifest) = await postgres.DeploymentAsync(campaign);
        await using var db = postgres.CreateContext(organizationId);
        var row = new DeviceDeployment
        {
            DeviceId = device.Id,
            DeploymentId = deployment.Id,
            ManifestId = manifest.Id,
            Status = DeviceDeploymentStatus.Downloading,
        };
        db.DeviceDeployments.Add(row);
        await db.SaveChangesAsync(Ct);

        var text = await db.Database.SqlQuery<string>(
            $"SELECT status AS \"Value\" FROM device_deployment WHERE id = {row.Id}").SingleAsync(Ct);
        Assert.Equal("downloading", text);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(
            $"UPDATE device_deployment SET status = 'done' WHERE id = {row.Id}", Ct));
        Assert.Equal("device_deployment_status_check", error.ConstraintName);
    }

    [Fact]
    public async Task A_device_has_at_most_one_pending_assignment()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var campaign = await postgres.CampaignAsync(organizationId);
        var (deployment, _) = await postgres.DeploymentAsync(campaign);
        await using var db = postgres.CreateContext(organizationId);
        var pending = new DevicePendingAssignment { DeviceId = device.Id, DeploymentId = deployment.Id };
        db.DevicePendingAssignments.Add(pending);
        await db.SaveChangesAsync(Ct);
        Assert.Equal(PendingAssignmentStatus.Preparing, pending.Status);

        await using var other = postgres.CreateContext(organizationId);
        other.DevicePendingAssignments.Add(new DevicePendingAssignment { DeviceId = device.Id, DeploymentId = deployment.Id });

        await AssertViolatesAsync(other, PostgresErrorCodes.UniqueViolation, "device_pending_assignment_pkey");
    }

    [Fact]
    public async Task A_pending_assignment_can_fail_but_has_no_other_status()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var campaign = await postgres.CampaignAsync(organizationId);
        var (deployment, _) = await postgres.DeploymentAsync(campaign);
        await using var db = postgres.CreateContext(organizationId);
        var pending = new DevicePendingAssignment
        {
            DeviceId = device.Id,
            DeploymentId = deployment.Id,
            Status = PendingAssignmentStatus.Failed,
            ErrorCode = "rendition_failed",
        };
        db.DevicePendingAssignments.Add(pending);
        await db.SaveChangesAsync(Ct);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync(
            $"UPDATE device_pending_assignment SET status = 'ready' WHERE device_id = {device.Id}", Ct));

        Assert.Equal("device_pending_assignment_status_check", error.ConstraintName);
    }

    [Fact]
    public async Task A_deployment_with_assignments_cannot_be_deleted()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var campaign = await postgres.CampaignAsync(organizationId);
        var (deployment, _) = await postgres.DeploymentAsync(campaign, version: 1);
        var (_, otherManifest) = await postgres.DeploymentAsync(campaign, version: 2);
        await using var db = postgres.CreateContext(organizationId);
        // The manifest belongs to the other deployment (the database does not tie them together), and
        // this deployment's own manifest goes first, so only the device_deployment FK can block.
        db.DeviceDeployments.Add(new DeviceDeployment { DeviceId = device.Id, DeploymentId = deployment.Id, ManifestId = otherManifest.Id });
        await db.SaveChangesAsync(Ct);
        await db.DeploymentManifests.Where(m => m.DeploymentId == deployment.Id).ExecuteDeleteAsync(Ct);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Deployments.Where(d => d.Id == deployment.Id).ExecuteDeleteAsync(Ct));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal("device_deployment_deployment_id_fkey", error.ConstraintName);
    }

    private static async Task AssertViolatesAsync(DbContext db, string sqlState, string constraint)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        var postgresError = Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(sqlState, postgresError.SqlState);
        Assert.Equal(constraint, postgresError.ConstraintName);
    }
}
