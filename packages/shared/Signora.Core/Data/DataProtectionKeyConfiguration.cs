using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Signora.Core.Data;

/// <summary>
/// The API's Data Protection key ring (database-schema.md §2.10). A platform table. The library's
/// entity keeps its identity <c>int</c> key, the one exception to the UUIDv7 rule; only the name
/// is ours.
/// </summary>
internal sealed class DataProtectionKeyConfiguration : IEntityTypeConfiguration<DataProtectionKey>
{
    public void Configure(EntityTypeBuilder<DataProtectionKey> builder) => builder.ToTable("data_protection_key");
}
