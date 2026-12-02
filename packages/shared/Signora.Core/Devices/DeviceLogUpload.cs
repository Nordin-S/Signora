using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Devices;

/// <summary>
/// A diagnostic bundle a device uploaded for an <c>upload_logs</c> command (database-schema.md §2.3).
/// The unique <c>command_id</c> is what limits a device to one upload per command (security.md DEV-4).
/// </summary>
public sealed class DeviceLogUpload : Entity, IHasCreatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid DeviceId { get; init; }

    /// <summary>Null once the command row is gone.</summary>
    public Guid? CommandId { get; init; }

    public required string StorageKey { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// How long a bundle is kept: the bucket's <c>logs/</c> lifecycle rule (infrastructure.md §6) expires the object after
    /// this long. <c>ExpireCommands</c> prunes older rows, and the list and download endpoints offer none.
    /// </summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>Under <c>logs/</c>, which the bucket's lifecycle rule expires after 30 days (infrastructure.md §6).</summary>
    public static string KeyFor(Guid organizationId, Guid deviceId, Guid id) => $"logs/{organizationId}/{deviceId}/{id}.jsonl.gz";
}

internal sealed class DeviceLogUploadConfiguration : IEntityTypeConfiguration<DeviceLogUpload>
{
    public void Configure(EntityTypeBuilder<DeviceLogUpload> e)
    {
        e.ToTable("device_log_upload");
        e.HasOne<Organization>().WithMany().HasForeignKey(u => u.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_log_upload_organization_id_fkey");
        e.HasOne<Device>().WithMany().HasForeignKey(u => u.DeviceId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("device_log_upload_device_id_fkey");
        e.HasOne<DeviceCommand>().WithMany().HasForeignKey(u => u.CommandId)
            .OnDelete(DeleteBehavior.SetNull).HasConstraintName("device_log_upload_command_id_fkey");
        e.HasIndex(u => new { u.DeviceId, u.CreatedAt }).IsDescending(false, true).HasDatabaseName("device_log_upload_device_idx");
        // One upload per command (api-spec.md §8.7).
        e.HasIndex(u => u.CommandId).IsUnique().HasDatabaseName("device_log_upload_command_key");
    }
}
