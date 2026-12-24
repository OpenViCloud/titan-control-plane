using FastEndpoints;
using Titan.Application.Queries.Compute.Function;
using Titan.Application.Queries.Compute.Function.Contracts;

namespace Titan.Infrastructure.Endpoints.Function;

public class ListFunctionHostnamesEndpoint(ListFunctionHostnamesQueryHandler handler)
    : EndpointWithoutRequest<List<FunctionHostnameQueryResult>>
{
    public override void Configure()
    {
        Get("v1/tenant/functions/{functionId:guid}/hostnames");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        await SendAsync(await handler.HandleAsync(new ListFunctionHostnamesQuery(Route<Guid>("functionId")), ct), cancellation: ct);
    }
}
