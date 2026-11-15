namespace Signora.Core.Tenancy;

/// <summary>A row that belongs to one organization: filtered and stamped by tenant (database-schema.md §3).</summary>
public interface ITenantOwned
{
    Guid OrganizationId { get; set; }
}

/// <summary>
/// The organization the current unit of work acts for. Scoped: the API sets it per request from the
/// session or device token; a background job sets it per organization it works on. Unset means no
/// tenant, so tenant-owned queries return nothing and tenant-owned writes throw.
/// </summary>
public sealed class TenantContext
{
    public Guid? OrganizationId { get; private set; }

    /// <summary>Sees platform-level audit entries (organization_id NULL) as well.</summary>
    public bool IsPlatformAdmin { get; private set; }

    public void Set(Guid organizationId, bool isPlatformAdmin = false)
    {
        if (OrganizationId is { } current && (current != organizationId || IsPlatformAdmin != isPlatformAdmin))
        {
            throw new InvalidOperationException("The tenant of a unit of work cannot change.");
        }

        OrganizationId = organizationId;
        IsPlatformAdmin = isPlatformAdmin;
    }
}
