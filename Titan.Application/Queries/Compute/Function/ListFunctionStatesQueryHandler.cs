using Titan.Application.Queries.Compute.Function.Contracts;
using Titan.Domain.Repositories;

namespace Titan.Application.Queries.Compute.Function;

// The status of each function the worker asks about, for its sweep (titan-ops
// features/ovc-function/design.md#leftover-sweep). An id Titan does not know in the cluster is left out, never answered as
// Deleted: a database brought back from an older backup does not know the functions made since, and they still run.
public class ListFunctionStatesQueryHandler(IFunctionRepository repo)
{
    public async Task<List<FunctionStateQueryResult>> HandleAsync(ListFunctionStatesQuery query, CancellationToken ct = default)
    {
        var statuses = await repo.ReadStatusesInClusterAsync(query.ClusterId, query.FunctionIds, ct);
        return statuses.Select(s => new FunctionStateQueryResult(s.Key, s.Value.ToString())).ToList();
    }
}
