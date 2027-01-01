using Titan.Domain.Aggregates.Function;

namespace Titan.Domain.Repositories;

// Every read loads the versions, which say which one runs, deploys or is kept, and the custom hostnames.
public interface IFunctionRepository
{
    Task<Function?> FindByIdAsync(Guid id, CancellationToken ct = default);
    /// The same, with the function's row locked until this context's next save commits: two operations, or an operation
    /// and a report, take turns, and the second sees what the first left waiting
    /// (titan-ops architecture/resource-lifecycle.md#one-key-per-operation).
    Task<Function?> FindByIdForUpdateAsync(Guid id, CancellationToken ct = default);
    /// Not Deleted, newest first.
    Task<List<Function>> ListByTenantAsync(Guid tenantId, CancellationToken ct = default);
    /// Every function of the tenant not Deleted, tracked, their rows locked until this context's next save commits: a
    /// tenant's suspension, a deploy (which reads the instances the tenant keeps running) and a report of one of its
    /// functions take turns.
    Task<List<Function>> LockByTenantAsync(Guid tenantId, CancellationToken ct = default);
    /// Function.MaxPerTenant: every function not Deleted (Function.OccupiesQuota).
    Task<int> CountActiveByTenantAsync(Guid tenantId, CancellationToken ct = default);
    /// The reconciler's set in one function cluster: a version has run, not Deleted (Function.IsReconcilable).
    Task<List<Function>> ListReconcilableInClusterAsync(string clusterId, CancellationToken ct = default);
    /// Functions holding a version whose code the cleanup job removes (Function.VersionsToClean): a discarded version, or
    /// any version of a Deleted function. Untracked.
    Task<List<Function>> ListWithCodeToCleanAsync(CancellationToken ct = default);
    /// The status of each of these functions that exists in this cluster, Deleted ones too: an id left out is one Titan
    /// does not know there.
    Task<Dictionary<Guid, FunctionStatus>> ReadStatusesInClusterAsync(string clusterId, IReadOnlyCollection<Guid> functionIds, CancellationToken ct = default);
    /// Which of these versions have a row.
    Task<HashSet<Guid>> FindVersionsWithARowAsync(IReadOnlyCollection<Guid> versionIds, CancellationToken ct = default);
    /// Whether a hostname not Deleted of any function, of any tenant, has this name (!FunctionHostname.IsDeleted).
    Task<bool> HostnameIsHeldAsync(CustomHostname hostname, CancellationToken ct = default);
    /// Functions holding a hostname the expiry job deletes (FunctionHostname.IsExpiredAt). Untracked.
    Task<List<Function>> ListWithExpiredHostnamesAsync(DateTimeOffset now, CancellationToken ct = default);
    void Add(Function function);
    Task SaveAsync(CancellationToken ct = default);
}
