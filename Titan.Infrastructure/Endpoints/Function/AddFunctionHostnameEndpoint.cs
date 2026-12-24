using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Infrastructure.Auth;

namespace Titan.Infrastructure.Endpoints.Function;

// 201 with the id: the hostname is recorded Creating and its add waits for the worker; the list shows its status
// (titan-ops architecture/http-contract.md#create-returns-id, features/ovc-function/design.md#function-custom-domain).
public class AddFunctionHostnameEndpoint(AddFunctionHostnameCommandHandler handler)
    : Endpoint<AddFunctionHostnameBody, AddFunctionHostnameCommandResult>, IRequiresIdempotencyKey
{
    public override void Configure()
    {
        Post("v1/tenant/functions/{functionId:guid}/hostnames");
        Description(b => b.ClearDefaultProduces(200).Produces<AddFunctionHostnameCommandResult>(201, "application/json"));
    }

    public override async Task HandleAsync(AddFunctionHostnameBody body, CancellationToken ct)
    {
        var result = await handler.HandleAsync(new AddFunctionHostnameCommand(Route<Guid>("functionId"), body.Hostname), ct);
        await SendAsync(result, 201, ct);
    }
}

public record AddFunctionHostnameBody(string Hostname);
