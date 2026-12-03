using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Signora.Core.Advertisements;
using Signora.Core.Audit;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Playback;
using Signora.Core.Playlists;
using Signora.Core.Releases;
using Signora.Core.Tenancy;

namespace Signora.Core.Data;

/// <summary>
/// The one DbContext for the API and the worker. Naming is snake_case (EFCore.NamingConventions);
/// conventions shared by every table are applied in <see cref="ApplyTableConventions"/>. Tenant
/// isolation lives here and in <see cref="TenantInterceptor"/> only (database-schema.md §3).
/// </summary>
public sealed class SignoraDbContext(DbContextOptions<SignoraDbContext> options, TenantContext tenant) : DbContext(options)
{
    /// <summary>The query filter name. Bypassing it is allowed only in <c>Signora.Core/CrossTenant/</c>.</summary>
    public const string TenantFilter = "tenant";

    /// <summary>
    /// Hides soft-deleted media assets (database-schema.md §4.2). Separate from <see cref="TenantFilter"/>,
    /// so the purge job (in <c>Signora.Core/CrossTenant/</c>) can bypass this one alone.
    /// </summary>
    public const string SoftDeleteFilter = "soft_delete";

    public TenantContext Tenant { get; } = tenant;

    /// <summary>
    /// The tenant's own organization row; empty without a tenant. organization is a platform table
    /// (no filter), so endpoints read "their" organization through this, never by hand.
    /// </summary>
    public IQueryable<Organization> CurrentOrganization => Organizations.Where(o => o.Id == Tenant.OrganizationId);

    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<AuditLog> AuditLog => Set<AuditLog>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DevicePairing> DevicePairings => Set<DevicePairing>();
    public DbSet<DeviceCredential> DeviceCredentials => Set<DeviceCredential>();
    public DbSet<DeviceAuthChallenge> DeviceAuthChallenges => Set<DeviceAuthChallenge>();
    public DbSet<DeviceAccessToken> DeviceAccessTokens => Set<DeviceAccessToken>();
    public DbSet<DeviceState> DeviceStates => Set<DeviceState>();
    public DbSet<DeviceHeartbeat> DeviceHeartbeats => Set<DeviceHeartbeat>();
    public DbSet<DeviceCommand> DeviceCommands => Set<DeviceCommand>();
    public DbSet<DeviceLogUpload> DeviceLogUploads => Set<DeviceLogUpload>();
    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();
    public DbSet<MediaRendition> MediaRenditions => Set<MediaRendition>();
    public DbSet<RotatedRendition> RotatedRenditions => Set<RotatedRendition>();
    public DbSet<Advertisement> Advertisements => Set<Advertisement>();
    public DbSet<Playlist> Playlists => Set<Playlist>();
    public DbSet<PlaylistItem> PlaylistItems => Set<PlaylistItem>();
    public DbSet<Campaign> Campaigns => Set<Campaign>();
    public DbSet<CampaignTarget> CampaignTargets => Set<CampaignTarget>();
    public DbSet<Deployment> Deployments => Set<Deployment>();
    public DbSet<DeploymentManifest> DeploymentManifests => Set<DeploymentManifest>();
    public DbSet<DeviceDeployment> DeviceDeployments => Set<DeviceDeployment>();
    public DbSet<DevicePendingAssignment> DevicePendingAssignments => Set<DevicePendingAssignment>();
    public DbSet<PlayerRelease> PlayerReleases => Set<PlayerRelease>();

    /// <summary>The API's Data Protection key ring (database-schema.md §2.10); a platform table.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    /// <summary>Read only: ingest writes the partitioned table with raw SQL (database-schema.md §2.7).</summary>
    public DbSet<PlaybackEvent> PlaybackEvents => Set<PlaybackEvent>();

    /// <summary>
    /// No automatic index per foreign key: every index is declared, named and justified by a query
    /// (database-schema.md lists them).
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Remove<ForeignKeyIndexConvention>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(SignoraDbContext).Assembly);
        ApplyTableConventions(modelBuilder);
        ApplyTenantFilters(modelBuilder);
    }

    /// <summary>
    /// Every <see cref="ITenantOwned"/> entity sees only the current tenant's rows; with no tenant,
    /// none. audit_log has a nullable organization: platform admins also see the NULL (platform) rows.
    /// The filters read <see cref="Tenant"/> per context instance, so one cached model serves all.
    /// </summary>
    private void ApplyTenantFilters(ModelBuilder modelBuilder)
    {
        var apply = typeof(SignoraDbContext).GetMethod(nameof(ApplyTenantFilter), BindingFlags.NonPublic | BindingFlags.Instance)!;
        foreach (var entity in modelBuilder.Model.GetEntityTypes().Where(e => typeof(ITenantOwned).IsAssignableFrom(e.ClrType)))
        {
            apply.MakeGenericMethod(entity.ClrType).Invoke(this, [modelBuilder]);
        }

        // The explicit null check matters: under EF's C# null semantics NULL == NULL is true, so
        // without it a context with no tenant would see every platform row.
        modelBuilder.Entity<AuditLog>().HasQueryFilter(TenantFilter, a =>
            (Tenant.OrganizationId != null && a.OrganizationId == Tenant.OrganizationId)
            || (a.OrganizationId == null && Tenant.IsPlatformAdmin));
    }

    private void ApplyTenantFilter<TEntity>(ModelBuilder modelBuilder)
        where TEntity : class, ITenantOwned =>
        modelBuilder.Entity<TEntity>().HasQueryFilter(TenantFilter, e => e.OrganizationId == Tenant.OrganizationId);

    /// <summary>database-schema.md §1, applied to every entity so no table can miss one.</summary>
    private static void ApplyTableConventions(ModelBuilder modelBuilder)
    {
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            entity.FindPrimaryKey()?.SetName($"{table}_pkey");

            if (typeof(Entity).IsAssignableFrom(entity.ClrType))
            {
                // Generated by the app (Entity.Id), so EF always sends it; the default is for manual inserts.
                var id = modelBuilder.Entity(entity.ClrType).Property(nameof(Entity.Id));
                id.ValueGeneratedNever().HasDefaultValueSql("uuidv7()");
            }

            if (typeof(IHasCreatedAt).IsAssignableFrom(entity.ClrType))
            {
                modelBuilder.Entity(entity.ClrType).Property(nameof(IHasCreatedAt.CreatedAt)).HasDefaultValueSql("now()");
            }

            if (typeof(IHasUpdatedAt).IsAssignableFrom(entity.ClrType))
            {
                modelBuilder.Entity(entity.ClrType).Property(nameof(IHasUpdatedAt.UpdatedAt)).HasDefaultValueSql("now()");
            }
        }
    }
}
