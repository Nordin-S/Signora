namespace Signora.Core.Data;

/// <summary>
/// Base for every table with a UUIDv7 primary key (database-schema.md §1). The app generates the
/// key, so it is known before the insert; the database default <c>uuidv7()</c> covers manual inserts.
/// </summary>
public abstract class Entity
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
}

/// <summary>Has <c>created_at</c>, set on insert by <see cref="TimestampInterceptor"/>.</summary>
public interface IHasCreatedAt
{
    DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Has <c>updated_at</c>, set on insert and update by <see cref="TimestampInterceptor"/>.</summary>
public interface IHasUpdatedAt
{
    DateTimeOffset UpdatedAt { get; set; }
}
