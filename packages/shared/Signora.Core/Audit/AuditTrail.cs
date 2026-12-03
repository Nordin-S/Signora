using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;

namespace Signora.Core.Audit;

/// <summary>
/// Writes audit entries (api-spec.md §6, database-schema.md §2.8). <see cref="Record(string, Entity, IReadOnlyDictionary{string, object?}?, bool)"/>
/// adds the row to the same <see cref="SignoraDbContext"/> as the change it describes, so the
/// caller's <c>SaveChanges</c> commits or rolls back both together. Call it before saving.
/// Changes made with <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> bypass the change tracker: record those
/// with explicit details.
/// </summary>
public sealed partial class AuditTrail(SignoraDbContext db, IAuditActorSource actors)
{
    /// <summary>Same JSON shape as the API: camelCase names and keys, snake_case enum values.</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower), new IpAddressConverter() },
    };

    /// <summary>Set by the timestamp interceptor, not changes anyone made. Row versions are found by metadata.</summary>
    private static readonly HashSet<string> Timestamps = [nameof(IHasCreatedAt.CreatedAt), nameof(IHasUpdatedAt.UpdatedAt)];

    /// <summary>
    /// Records an action on a tracked entity. If it is modified, <c>details.changes</c> lists each
    /// field whose value changed, with old and new: <c>{"changes":{"name":{"old":"A","new":"B"}}}</c>.
    /// Fields with secret-like names (<see cref="IsSecretLike"/>) are left out, not recorded.
    /// </summary>
    /// <param name="platform">
    /// A platform-level event (<c>release.published</c>): recorded with <c>organization_id</c> NULL,
    /// not under the organization the acting platform admin happens to be signed into. Members who are
    /// not platform admins never see it (the query filter); an organization's audit view must still
    /// filter <c>organization_id IS NOT NULL</c>, because a platform admin's filter admits NULL rows.
    /// </param>
    public AuditLog Record(string action, Entity target, IReadOnlyDictionary<string, object?>? details = null, bool platform = false)
    {
        var entry = db.Entry(target);
        var changes = new JsonObject();
        if (entry.State == EntityState.Modified)
        {
            // IsModified alone is not enough: DbSet.Update marks every property modified.
            var changed = entry.Properties.Where(p =>
                p.IsModified
                && !Equals(p.OriginalValue, p.CurrentValue)
                && !p.Metadata.IsConcurrencyToken
                && !Timestamps.Contains(p.Metadata.Name));
            foreach (var property in changed)
            {
                var name = JsonNamingPolicy.CamelCase.ConvertName(property.Metadata.Name);
                if (IsSecretLike(name))
                {
                    continue;
                }

                changes[name] = new JsonObject
                {
                    ["old"] = JsonSerializer.SerializeToNode(property.OriginalValue, Json),
                    ["new"] = JsonSerializer.SerializeToNode(property.CurrentValue, Json),
                };
            }
        }

        var body = ToJson(details);
        if (changes.Count > 0)
        {
            if (!body.TryAdd("changes", changes))
            {
                throw new ArgumentException("'changes' is filled from the tracked entity; use another key.", nameof(details));
            }
        }

        return Add(action, entry.Metadata.GetTableName(), target.Id, body, platform);
    }

    /// <summary>Records an action without a tracked entity, for example a denied login.</summary>
    public AuditLog Record(
        string action,
        string? targetType = null,
        Guid? targetId = null,
        IReadOnlyDictionary<string, object?>? details = null,
        bool platform = false) =>
        Add(action, targetType, targetId, ToJson(details), platform);

    /// <summary>
    /// True for names that suggest a secret: token, secret, password, code (pairing codes) and url
    /// (presigned and claim URLs carry signatures or codes). api-spec.md §6: details never hold them.
    /// </summary>
    internal static bool IsSecretLike(string key) => SecretLike().IsMatch(key);

    private AuditLog Add(string action, string? targetType, Guid? targetId, JsonObject details, bool platform)
    {
        if (!ActionFormat().IsMatch(action))
        {
            throw new ArgumentException($"Audit action '{action}' is not like 'device.revoked'.", nameof(action));
        }

        RejectSecrets(details, "details");
        var actor = actors.Current;
        var row = new AuditLog
        {
            // The tenant, so the entry can only ever land in the organization the change is for.
            // No tenant (a denied login) or a platform event: a platform-level row.
            OrganizationId = platform ? null : db.Tenant.OrganizationId,
            ActorType = actor.Type,
            ActorUserId = actor.UserId,
            ActorDeviceId = actor.DeviceId,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Details = details.ToJsonString(),
            Ip = actor.Ip,
            UserAgent = actor.UserAgent,
        };
        db.AuditLog.Add(row);
        return row;
    }

    private static JsonObject ToJson(IReadOnlyDictionary<string, object?>? details) =>
        details is null
            ? []
            : JsonSerializer.SerializeToNode(details, Json)!.AsObject();

    /// <summary>Walks every key, nested ones included, so a secret cannot hide one level down.</summary>
    private static void RejectSecrets(JsonNode? node, string path)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (IsSecretLike(key))
                    {
                        throw new ArgumentException($"Audit details must not contain secrets: '{path}.{key}'.");
                    }

                    RejectSecrets(value, $"{path}.{key}");
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    RejectSecrets(item, path + "[]");
                }

                break;
        }
    }

    /// <summary>inet columns map to <see cref="IPAddress"/>, which System.Text.Json cannot write.</summary>
    private sealed class IpAddressConverter : JsonConverter<IPAddress>
    {
        public override IPAddress Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            IPAddress.Parse(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, IPAddress value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }

    [GeneratedRegex("token|secret|password|code|url", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretLike();

    [GeneratedRegex(@"^[a-z]+(\.[a-z_]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex ActionFormat();
}
