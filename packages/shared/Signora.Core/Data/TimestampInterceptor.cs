using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Signora.Core.Data;

/// <summary>
/// Sets <c>created_at</c> and <c>updated_at</c> on save (database-schema.md §1: an interceptor, not
/// triggers). One timestamp per save, so rows written together carry the same time.
/// </summary>
public sealed class TimestampInterceptor(TimeProvider time) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Stamp(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Stamp(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Stamp(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        var now = time.GetUtcNow();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.Entity is IHasCreatedAt created)
            {
                if (entry.State == EntityState.Added)
                {
                    created.CreatedAt = now;
                }
                else if (entry.State == EntityState.Modified)
                {
                    // An attached, fully "modified" entity (DbSet.Update) must not rewrite created_at.
                    entry.Property(nameof(IHasCreatedAt.CreatedAt)).IsModified = false;
                }
            }

            if (entry.State is EntityState.Added or EntityState.Modified && entry.Entity is IHasUpdatedAt updated)
            {
                updated.UpdatedAt = now;
            }
        }
    }
}
