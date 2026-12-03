using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Signora.Core.Data;

/// <summary>
/// One element of the API's Data Protection key ring (database-schema.md §2.10). A platform table.
/// Read and written by the API's <c>IXmlRepository</c>; rows are only ever inserted.
/// </summary>
public sealed class DataProtectionKey : Entity, IHasCreatedAt
{
    public string? FriendlyName { get; init; }

    /// <summary>The key (or revocation) element, unencrypted (security.md WEB-8, R11).</summary>
    public required string Xml { get; init; }

    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class DataProtectionKeyConfiguration : IEntityTypeConfiguration<DataProtectionKey>
{
    public void Configure(EntityTypeBuilder<DataProtectionKey> builder) => builder.ToTable("data_protection_key");
}
