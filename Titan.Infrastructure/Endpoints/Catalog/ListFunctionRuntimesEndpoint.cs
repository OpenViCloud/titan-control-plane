using FastEndpoints;
using Titan.Application.Queries.Catalog.FunctionRuntime;
using Titan.Application.Queries.Catalog.FunctionRuntime.Contracts;

namespace Titan.Infrastructure.Endpoints.Catalog;

// The customer's read of the runtime catalog; the operator's is GET v1/admin/function-runtimes.
public class ListFunctionRuntimesEndpoint(ListFunctionRuntimesQueryHandler handler)
    : EndpointWithoutRequest<List<FunctionRuntimeQueryResult>>
{
    public override void Configure()
    {
        Get("v1/function-runtimes");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        await SendAsync(await handler.HandleAsync(new ListFunctionRuntimesQuery(), ct), cancellation: ct);
    }
}
