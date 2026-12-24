using Titan.Domain.Aggregates.Function;
using Titan.Application.Queries.Compute.Function.Contracts;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Queries.Compute.Function;

// Read side of the function reconciler of one function cluster. currentExistence is the worker's own word: Exists when
// Titan last knew the Knative Service to be there (Function.IsSeenOnTheCluster), NotFound otherwise. No ICurrentUser:
// the reconciler acts for no tenant; the endpoint authenticates it by X-Internal-Token.
public class ListReconcilableFunctionsQueryHandler(IFunctionRepository repo)
{
    public async Task<List<ReconcilableFunctionQueryResult>> HandleAsync(ListReconcilableFunctionsQuery query, CancellationToken ct = default)
    {
        var rows = await repo.ListReconcilableInClusterAsync(query.ClusterId, ct);
        return rows.Select(f => new ReconcilableFunctionQueryResult(f.Id, f.TenantId, f.IsSeenOnTheCluster ? "Exists" : "NotFound",
                DesiredOf(f.DesiredOnTheCluster()), HostnamesOf(f)))
            .ToList();
    }

    private static List<ReconcilableFunctionHostnameQueryResult> HostnamesOf(FunctionAggregate function) =>
        function.Hostnames
            .Where(h => !h.IsDeleted && h.Status != FunctionHostnameStatus.Failed)
            .Select(h => new ReconcilableFunctionHostnameQueryResult(h.Id, h.Hostname.Value, h.InstanceStatus?.ToString()))
            .ToList();

    private static ReconcilableFunctionDesiredQueryResult? DesiredOf(Domain.Aggregates.Function.FunctionDesired? desired)
    {
        if (desired == null)
        {
            return null;
        }
        return new ReconcilableFunctionDesiredQueryResult(desired.VersionId, desired.Schedule, desired.Suspended, desired.KeyGeneration);
    }
}
