using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Signora.Core.Data;

namespace Signora.Core.Tenancy;

/// <summary>
/// Stamps <c>organization_id</c> on new tenant-owned rows and refuses any write to another
/// organization's row (database-schema.md §3, step 3). Query filters cover reads; this covers
/// entities that reach the context without a query (Add, Attach, Update).
/// </summary>
public sealed class TenantInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Check(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Check(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Check(DbContext? context)
    {
        if (context is not SignoraDbContext db)
        {
            return;
        }

        foreach (var entry in db.ChangeTracker.Entries<ITenantOwned>())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached)
            {
                continue;
            }

            var tenant = db.Tenant.OrganizationId
                ?? throw new InvalidOperationException($"Writing {entry.Metadata.ClrType.Name} needs a tenant.");

            if (entry.State == EntityState.Added && entry.Entity.OrganizationId == Guid.Empty)
            {
                entry.Entity.OrganizationId = tenant;
            }

            var original = entry.State == EntityState.Added
                ? entry.Entity.OrganizationId
                : entry.Property(e => e.OrganizationId).OriginalValue;
            if (entry.Entity.OrganizationId != tenant || original != tenant)
            {
                throw new InvalidOperationException(
                    $"{entry.Metadata.ClrType.Name} {entry.State} for another organization than the current tenant.");
            }
        }
    }
}
