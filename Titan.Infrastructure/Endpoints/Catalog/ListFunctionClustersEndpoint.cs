using FastEndpoints;
using Titan.Application.Abstractions;
using Titan.Application.Queries.Catalog.FunctionCluster;
using Titan.Application.Queries.Catalog.FunctionCluster.Contracts;

namespace Titan.Infrastructure.Endpoints.Catalog;

// A caller with a token, unlike GET /v1/clusters: only a customer creating a function reads it.
public class ListFunctionClustersEndpoint(ListFunctionClustersQueryHandler handler) : EndpointWithoutRequest<List<ClusterInfo>>
{
    public override void Configure()
    {
        Get("v1/function-clusters");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        await SendAsync(await handler.HandleAsync(new ListFunctionClustersQuery(), ct), cancellation: ct);
    }
}
