using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using FluentValidation;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Domain.Aggregates.Function;
using Titan.Infrastructure.Auth;

namespace Titan.Infrastructure.Endpoints.Function;

// A POST that makes a generation of the key, so it answers 201 with its number and takes an Idempotency-Key like every
// create (titan-ops architecture/http-contract.md#create-returns-id). A function something runs on holds the new key once
// it is Active again, and a function nothing runs on at once: the customer reads the function back.
public class SetFunctionKeyEndpoint(SetFunctionKeyCommandHandler handler)
    : Endpoint<SetFunctionKeyBody, SetFunctionKeyCommandResult>, IRequiresIdempotencyKey
{
    public override void Configure()
    {
        Post("v1/tenant/functions/{functionId:guid}/key");
        Options(b => b.WithMetadata(new FreeText("key", "random text of a fixed shape, stored as a hash")));
        Description(b => b.ClearDefaultProduces(200).Produces<SetFunctionKeyCommandResult>(201, "application/json"));
    }

    public override async Task HandleAsync(SetFunctionKeyBody body, CancellationToken ct)
    {
        var result = await handler.HandleAsync(new SetFunctionKeyCommand(Route<Guid>("functionId"), body.Key!), ct);
        await SendAsync(result, 201, ct);
    }
}

public class SetFunctionKeyValidator : Validator<SetFunctionKeyBody>
{
    public SetFunctionKeyValidator()
    {
        RuleFor(x => x.Key).Must(k => k != null && FunctionKeySecret.IsWellFormed(k))
            .WithMessage("A function key is \"ovcf_\" and 43 letters, digits, hyphens or underscores.");
    }
}

// The JSON body; SetFunctionKeyCommand additionally carries the route's function id.
public record SetFunctionKeyBody(string? Key)
{
    // A record prints every property: the key must never reach a log through ToString.
    protected virtual bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Key = ");
        builder.Append(Key == null ? "null" : "***");
        return true;
    }
}
