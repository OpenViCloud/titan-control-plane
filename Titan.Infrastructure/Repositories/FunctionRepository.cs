using Microsoft.EntityFrameworkCore;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Repositories;
using Titan.Infrastructure.Persistence;

namespace Titan.Infrastructure.Repositories;

// Every state condition below is the SQL twin of a plain bool on Function
// (titan-ops architecture/domain-methods.md#plain-code); FunctionRepositoryStateTests runs every shape through both.
public class FunctionRepository(TitanDbContext db) : IFunctionRepository
{
    private IQueryable<Function> WithVersions() => db.Functions.Include(f => f.Versions).Include(f => f.Hostnames);

    // Untracked, so the locked read that follows in the same scope reads the row again instead of handing back what
    // this one tracked (ComputeOwnership.RequireFunctionAsync).
    public async Task<Function?> FindByIdAsync(Guid id, CancellationToken ct = default) =>
        await WithVersions().AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, ct);

    public async Task<Function?> FindByIdForUpdateAsync(Guid id, CancellationToken ct = default)
    {
        await db.LockRowAsync($"SELECT id FROM core.functions WHERE id = {id} FOR UPDATE", ct);
        return await WithVersions().FirstOrDefaultAsync(f => f.Id == id, ct);
    }

    // !Function.IsDeleted
    public async Task<List<Function>> ListByTenantAsync(Guid tenantId, CancellationToken ct = default) =>
        await WithVersions()
            .Where(f => f.TenantId == tenantId && f.Status != FunctionStatus.Deleted)
            .AsNoTracking()
            .OrderByDescending(f => f.CreatedAt)
            .ToListAsync(ct);

    // !Function.IsDeleted, as ListByTenantAsync; locked in id order, as every other lock of several rows.
    public async Task<List<Function>> LockByTenantAsync(Guid tenantId, CancellationToken ct = default)
    {
        await db.LockRowAsync(
            $"SELECT id FROM core.functions WHERE tenant_id = {tenantId} AND status <> 'Deleted' ORDER BY id FOR UPDATE", ct);
        return await WithVersions().Where(f => f.TenantId == tenantId && f.Status != FunctionStatus.Deleted).ToListAsync(ct);
    }

    // Function.OccupiesQuota
    public async Task<int> CountActiveByTenantAsync(Guid tenantId, CancellationToken ct = default) =>
        await db.Functions.CountAsync(f => f.TenantId == tenantId && f.Status != FunctionStatus.Deleted, ct);

    // Function.IsReconcilable; with the versions, for Function.DesiredOnTheCluster.
    public async Task<List<Function>> ListReconcilableInClusterAsync(string clusterId, CancellationToken ct = default) =>
        await WithVersions()
            .Where(f => f.ClusterId == clusterId && f.ExternalId != null && f.RunningVersionId != null && f.Status != FunctionStatus.Deleted)
            .AsNoTracking()
            .ToListAsync(ct);

    // Function.VersionsToClean is not empty
    public async Task<List<Function>> ListWithCodeToCleanAsync(CancellationToken ct = default) =>
        await WithVersions()
            .Where(f => f.Versions.Any(v => f.Status == FunctionStatus.Deleted || v.DiscardedAt != null))
            .AsNoTracking()
            .ToListAsync(ct);

    public async Task<Dictionary<Guid, FunctionStatus>> ReadStatusesInClusterAsync(
        string clusterId, IReadOnlyCollection<Guid> functionIds, CancellationToken ct = default) =>
        await db.Functions
            .Where(f => f.ClusterId == clusterId && functionIds.Contains(f.Id))
            .Select(f => new { f.Id, f.Status })
            .ToDictionaryAsync(f => f.Id, f => f.Status, ct);

    public async Task<HashSet<Guid>> FindVersionsWithARowAsync(IReadOnlyCollection<Guid> versionIds, CancellationToken ct = default) =>
        (await db.Set<FunctionVersion>().Where(v => versionIds.Contains(v.Id)).Select(v => v.Id).ToListAsync(ct)).ToHashSet();

    // !FunctionHostname.IsDeleted, over every tenant.
    public async Task<bool> HostnameIsHeldAsync(CustomHostname hostname, CancellationToken ct = default) =>
        await db.FunctionHostnames.AnyAsync(h => h.Hostname == hostname && h.Status != FunctionHostnameStatus.Deleted, ct);

    // FunctionHostname.IsExpiredAt
    public async Task<List<Function>> ListWithExpiredHostnamesAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        DateTimeOffset addedBefore = now - Function.HostnamesExpireUnactivatedAfter;
        return await WithVersions()
            .Where(f => f.Hostnames.Any(h => h.ActivatedAt == null
                                             && h.Status != FunctionHostnameStatus.Creating
                                             && h.Status != FunctionHostnameStatus.Deleting
                                             && h.Status != FunctionHostnameStatus.Deleted
                                             && h.CreatedAt <= addedBefore))
            .AsNoTracking()
            .ToListAsync(ct);
    }

    public void Add(Function function) => db.Functions.Add(function);

    public async Task SaveAsync(CancellationToken ct = default) => await db.SaveChangesAsync(ct);
}
