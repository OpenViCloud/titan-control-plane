using Titan.Domain.Aggregates.Function;
using Titan.Domain.Repositories;

namespace Titan.Tests.Fakes;

// In-memory IFunctionRepository for unit tests (titan-ops architecture/testing.md#doubles-only-in-unit-tests): each query
// asks the Domain bool whose SQL twin FunctionRepository writes. The same objects are handed out by every read, as a
// tracked context would; FunctionRepositoryStateTests runs the real repository's queries against the same bools.
public class FakeFunctionRepository(params Function[] seed) : IFunctionRepository
{
    public List<Function> Rows { get; } = [.. seed];
    public int Saves { get; private set; }

    /// The ids the locked read was asked for, in order: a test sees the handler asked for the lock.
    public List<Guid> Locked { get; } = [];

    public Task<Function?> FindByIdAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(Rows.FirstOrDefault(f => f.Id == id));

    public Task<Function?> FindByIdForUpdateAsync(Guid id, CancellationToken ct = default)
    {
        Locked.Add(id);
        return FindByIdAsync(id, ct);
    }

    public Task<List<Function>> ListByTenantAsync(Guid tenantId, CancellationToken ct = default) =>
        Task.FromResult(Rows.Where(f => f.TenantId == tenantId && !f.IsDeleted).OrderByDescending(f => f.CreatedAt).ToList());

    /// The tenants whose functions the locked list was asked for, in order.
    public List<Guid> LockedTenants { get; } = [];

    public Task<List<Function>> LockByTenantAsync(Guid tenantId, CancellationToken ct = default)
    {
        LockedTenants.Add(tenantId);
        return Task.FromResult(Rows.Where(f => f.TenantId == tenantId && !f.IsDeleted).ToList());
    }

    public Task<int> CountActiveByTenantAsync(Guid tenantId, CancellationToken ct = default) =>
        Task.FromResult(Rows.Count(f => f.TenantId == tenantId && f.OccupiesQuota));

    public Task<List<Function>> ListReconcilableInClusterAsync(string clusterId, CancellationToken ct = default) =>
        Task.FromResult(Rows.Where(f => f.ClusterId == clusterId && f.IsReconcilable).ToList());

    public Task<List<Function>> ListWithCodeToCleanAsync(CancellationToken ct = default) =>
        Task.FromResult(Rows.Where(f => f.VersionsToClean.Any()).ToList());

    public Task<Dictionary<Guid, FunctionStatus>> ReadStatusesInClusterAsync(
        string clusterId, IReadOnlyCollection<Guid> functionIds, CancellationToken ct = default) =>
        Task.FromResult(Rows.Where(f => f.ClusterId == clusterId && functionIds.Contains(f.Id)).ToDictionary(f => f.Id, f => f.Status));

    public Task<HashSet<Guid>> FindVersionsWithARowAsync(IReadOnlyCollection<Guid> versionIds, CancellationToken ct = default) =>
        Task.FromResult(Rows.SelectMany(f => f.Versions).Select(v => v.Id).Where(versionIds.Contains).ToHashSet());

    public Task<bool> HostnameIsHeldAsync(CustomHostname hostname, CancellationToken ct = default) =>
        Task.FromResult(Rows.Any(f => f.Hostnames.Any(h => !h.IsDeleted && h.Hostname == hostname)));

    public Task<List<Function>> ListWithExpiredHostnamesAsync(DateTimeOffset now, CancellationToken ct = default) =>
        Task.FromResult(Rows.Where(f => f.Hostnames.Any(h => h.IsExpiredAt(now))).ToList());

    public void Add(Function function) => Rows.Add(function);

    public Task SaveAsync(CancellationToken ct = default)
    {
        Saves++;
        return Task.CompletedTask;
    }
}
