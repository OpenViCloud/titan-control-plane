using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;

namespace Titan.Infrastructure.Endpoints.Function;

// 202 whether the worker deploys the running version without the key or nothing was to change: the URL is public once the
// function something runs on is Active again, and at once when nothing runs (titan-ops features/ovc-function/design.md#function-url).
public class RemoveFunctionKeyEndpoint(RemoveFunctionKeyCommandHandler handler) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Delete("v1/tenant/functions/{functionId:guid}/key");
        Description(b => b.ClearDefaultProduces(200).Produces(202));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        await handler.HandleAsync(new RemoveFunctionKeyCommand(Route<Guid>("functionId")), ct);
        await SendResultAsync(TypedResults.StatusCode(StatusCodes.Status202Accepted)); // titan-ops architecture/http-contract.md#async-actions-return-202: no body
    }
}
