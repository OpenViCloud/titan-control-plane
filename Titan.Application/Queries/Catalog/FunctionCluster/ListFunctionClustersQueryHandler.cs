using Titan.Application.Abstractions;
using Titan.Application.Options;
using Titan.Application.Queries.Catalog.FunctionCluster.Contracts;

namespace Titan.Application.Queries.Catalog.FunctionCluster;

// What a customer picks the function's cluster from (titan-ops features/ovc-function/design.md#function-surfaces). Kept apart
// from ListClustersQueryHandler: that list is the Incus clusters, and a function cluster is not one of them.
public class ListFunctionClustersQueryHandler(FunctionClusterOptions functionClusters)
{
    public Task<List<ClusterInfo>> HandleAsync(ListFunctionClustersQuery query, CancellationToken ct = default)
    {
        var clusters = functionClusters.Clusters
            .Select(c => new ClusterInfo(c.Id, c.Name))
            .ToList();
        return Task.FromResult(clusters);
    }
}
