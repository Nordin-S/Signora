using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;

namespace Signora.Core.Organizations;

/// <summary>
/// A person who can sign in. Platform-level, not tenant-owned (database-schema.md §2.1, §3).
/// The table is <c>app_user</c> because <c>user</c> is reserved in PostgreSQL.
/// </summary>
public sealed class AppUser : Entity, IHasCreatedAt
{
    /// <summary>
    /// Lowercased on assignment, so lookups (login binding by verified email) can compare with
    /// <c>==</c>. Unique on <c>lower(email)</c>.
    /// </summary>
    public required string Email
    {
        get;
        set => field = value.ToLowerInvariant();
    }
    public string? DisplayName { get; set; }

    /// <summary>Null until the first login binds the user (both or neither).</summary>
    public string? OidcIssuer { get; set; }
    public string? OidcSubject { get; set; }

    /// <summary>May publish player releases.</summary>
    public bool IsPlatformAdmin { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset? DisabledAt { get; set; }

    public uint Version { get; private set; }
}

internal sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    // app_user_email_key is an expression index on lower(email). EF Core cannot model it, so the
    // first migration creates it with SQL; declaring it here too would add a second, plain index.
    public void Configure(EntityTypeBuilder<AppUser> e)
    {
        e.ToTable("app_user", t => t.HasCheckConstraint(
            "app_user_oidc_check",
            "(oidc_issuer IS NULL) = (oidc_subject IS NULL)"));
        e.Property(u => u.IsPlatformAdmin).HasDefaultValue(false);
        e.HasIndex(u => new { u.OidcIssuer, u.OidcSubject }).IsUnique().HasDatabaseName("app_user_oidc_key");
        e.Property(u => u.Version).IsRowVersion();
    }
}
