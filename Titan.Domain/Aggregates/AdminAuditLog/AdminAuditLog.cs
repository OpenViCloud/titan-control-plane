
using Titan.Domain.Model;

namespace Titan.Domain.Aggregates.AdminAuditLog;

// Durable, append-only trace of admin writes (titan-ops architecture/tenancy-and-admin.md#admin-audit). Append-only
// by construction: no mutator, all setters private.
public class AdminAuditLog : IAggregateRoot
{
    public Guid Id { get; private set; }
    public string Action { get; private set; } = default!;              // e.g. "vm.delete.cross_tenant"
    public string ActorKeycloakUserId { get; private set; } = default!;
    public string ResourceType { get; private set; } = default!;        // e.g. "vm"
    public Guid ResourceId { get; private set; }                        // Guid.Empty on a platform row
    public Guid OwnerTenantId { get; private set; }                     // Guid.Empty = platform-scope
    public DateTimeOffset CreatedAt { get; private set; }

    /// What a platform row names instead of ResourceId: an offering's slug ("s"/"m"/"standard"), a finding's id.
    /// Null on a row that has an owning tenant.
    public string? ResourceKey { get; private set; }

    /// e.g. "161.388 -> 400000.000000": without it the trail says a price changed but not to what.
    public string? Detail { get; private set; }

    private AdminAuditLog() { }

    /// For what belongs to the platform, such as a price or a finding: OwnerTenantId is Guid.Empty. Readers must render
    /// that as "platform", not as a tenant whose id happens to be all zeros.
    public static AdminAuditLog CreatePlatform(
        string action, string? actorKeycloakUserId, string resourceType, string resourceKey, string detail) =>
        new()
        {
            Id = Guid.NewGuid(),
            Action = action,
            ActorKeycloakUserId = actorKeycloakUserId ?? "unknown",
            ResourceType = resourceType,
            ResourceId = Guid.Empty,
            OwnerTenantId = Guid.Empty,
            ResourceKey = resourceKey,
            Detail = detail,
            CreatedAt = DateTimeOffset.UtcNow
        };

    /// detail says what the action read or changed when the resource id alone does not, e.g. the source and the archive
    /// of a restore ("source=<id> backup=<key>"); null when the id says it all.
    public static AdminAuditLog Create(
        string action, string? actorKeycloakUserId, string resourceType, Guid resourceId, Guid ownerTenantId,
        string? detail = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            Action = action,
            // Never let a null identity drop the whole audit row.
            ActorKeycloakUserId = actorKeycloakUserId ?? "unknown",
            ResourceType = resourceType,
            ResourceId = resourceId,
            OwnerTenantId = ownerTenantId,
            Detail = detail,
            CreatedAt = DateTimeOffset.UtcNow
        };
}
