using FastEndpoints;
using Titan.Application.Queries.Catalog.FunctionSize;
using Titan.Application.Queries.Catalog.FunctionSize.Contracts;

namespace Titan.Infrastructure.Endpoints.Catalog;

// The sizes a function takes and what an instance of each costs an hour (titan-ops features/ovc-function/design.md#function-billing).
// Needs a token, like the other function catalog routes: no price page for a feature the production host does not offer
// (titan-ops features/public-site/design.md#docs-scope).
public class ListFunctionSizesEndpoint(ListFunctionSizesQueryHandler handler)
    : EndpointWithoutRequest<List<FunctionSizeQueryResult>>
{
    public override void Configure()
    {
        Get("v1/function-sizes");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        await SendAsync(await handler.HandleAsync(new ListFunctionSizesQuery(), ct), cancellation: ct);
    }
}
