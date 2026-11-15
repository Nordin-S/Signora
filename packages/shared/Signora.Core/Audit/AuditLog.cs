using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;

namespace Signora.Core.Audit;

public enum ActorType
{
    User,
    Device,
    System,
}

/// <summary>
/// An append-only record of a security-sensitive or administrative operation
/// (database-schema.md §2.8). <c>signora_app</c> can insert and select, never update or delete.
/// </summary>
public sealed class AuditLog : Entity
{
    /// <summary>Null for platform-level events.</summary>
    public Guid? OrganizationId { get; init; }

    /// <summary>Set by the database (<c>now()</c>) on insert.</summary>
    public DateTimeOffset OccurredAt { get; private set; }

    public ActorType ActorType { get; init; }

    /// <summary>No foreign key: the audit trail outlives users and devices.</summary>
    public Guid? ActorUserId { get; init; }
    public Guid? ActorDeviceId { get; init; }

    /// <summary>For example <c>device.revoked</c> (catalog: api-spec.md §6).</summary>
    public required string Action { get; init; }
    public string? TargetType { get; init; }
    public Guid? TargetId { get; init; }

    /// <summary>Changed fields as a JSON object (<c>jsonb</c>). Never secrets.</summary>
    public string Details { get; init; } = "{}";

    public IPAddress? Ip { get; init; }
    public string? UserAgent { get; init; }
}

internal sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> e)
    {
        e.ToTable("audit_log", t => t.HasCheckConstraint(
            "audit_log_actor_type_check",
            "actor_type IN ('user','device','system')"));
        e.HasOne<Organization>().WithMany().HasForeignKey(a => a.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("audit_log_organization_id_fkey");
        e.Property(a => a.OccurredAt).HasDefaultValueSql("now()").ValueGeneratedOnAdd();
        e.Property(a => a.ActorType).HasConversion<SnakeCaseEnumConverter<ActorType>>();
        e.Property(a => a.Details).HasColumnType("jsonb").HasDefaultValueSql("'{}'");
        e.HasIndex(a => new { a.OrganizationId, a.OccurredAt })
            .IsDescending(false, true)
            .HasDatabaseName("audit_log_org_time_idx");
        e.HasIndex(a => new { a.TargetType, a.TargetId }).HasDatabaseName("audit_log_target_idx");
    }
}
