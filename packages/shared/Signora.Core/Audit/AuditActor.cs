using System.Net;

namespace Signora.Core.Audit;

/// <summary>
/// Who did it, from where (database-schema.md §2.8). Built per request or per job. The entry's
/// organization is the unit of work's tenant, not part of the actor.
/// </summary>
public sealed record AuditActor(
    ActorType Type,
    Guid? UserId = null,
    Guid? DeviceId = null,
    IPAddress? Ip = null,
    string? UserAgent = null);

/// <summary>
/// The actor of the current unit of work. The API reads it from the request; Core cannot depend on
/// HTTP, hence the interface.
/// </summary>
public interface IAuditActorSource
{
    AuditActor Current { get; }
}

/// <summary>The actor of work no person or device started: startup bootstrap, background jobs.</summary>
public sealed class SystemAuditActorSource : IAuditActorSource
{
    public static readonly SystemAuditActorSource Instance = new();

    public AuditActor Current { get; } = new(ActorType.System);
}
