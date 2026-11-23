using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Tenancy;

namespace Signora.Core.Playback;

/// <summary>
/// One proof-of-play event (database-schema.md §2.7). A read model: the ingest endpoint writes the table with raw SQL
/// (a multi-row <c>INSERT … ON CONFLICT</c>), and the table is partitioned and created by the migration's SQL, so
/// EF only reads it, and the tenant filter covers every reader.
/// </summary>
public sealed class PlaybackEvent : ITenantOwned
{
    public Guid Id { get; init; }
    public Guid OrganizationId { get; set; }
    public Guid DeviceId { get; init; }
    public Guid DeploymentId { get; init; }
    public required string ManifestHash { get; init; }
    public Guid ItemId { get; init; }
    public Guid AdvertisementId { get; init; }
    public required string AssetChecksum { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset EndedAt { get; init; }
    public int DurationMs { get; init; }
    public required string Status { get; init; }
    public string? ErrorCode { get; init; }
    public bool ClockSynced { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
}

internal sealed class PlaybackEventConfiguration : IEntityTypeConfiguration<PlaybackEvent>
{
    public void Configure(EntityTypeBuilder<PlaybackEvent> e)
    {
        // The migration's SQL creates the partitioned table; EF must not.
        e.ToTable("playback_event", t => t.ExcludeFromMigrations());
        e.HasKey(p => new { p.Id, p.StartedAt });
    }
}
