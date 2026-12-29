using System.Globalization;
using FastEndpoints;
using FluentValidation;
using Titan.Application.Commands.Catalog.FunctionSize;
using Titan.Application.Commands.Catalog.FunctionSize.Contracts;
using Titan.Application.Exceptions;

namespace Titan.Infrastructure.Endpoints.Catalog;

// titan-ops architecture/money-and-wallet.md#price-belongs-to-offering
public class UpdateFunctionSizePriceEndpoint(UpdateFunctionSizePriceCommandHandler handler)
    : Endpoint<UpdateFunctionSizePriceRequest>
{
    public override void Configure()
    {
        Patch("v1/admin/function-sizes/{memoryMiB}/price");
        Roles("platform-admin");
    }

    public override async Task HandleAsync(UpdateFunctionSizePriceRequest req, CancellationToken ct)
    {
        if (!int.TryParse(Route<string>("memoryMiB"), NumberStyles.None, CultureInfo.InvariantCulture, out int memoryMiB))
        {
            throw new BadRequestException("VALIDATION_ERROR", WrongType.OfParameter("memoryMiB"));
        }
        await handler.HandleAsync(new UpdateFunctionSizePriceCommand(memoryMiB, req.PricePerHour), ct);
        await SendNoContentAsync(ct);
    }
}

// The JSON body; UpdateFunctionSizePriceCommand additionally carries the route's memory (titan-ops architecture/code-structure.md#command-is-wire-contract).
public record UpdateFunctionSizePriceRequest(decimal PricePerHour);

public class UpdateFunctionSizePriceValidator : Validator<UpdateFunctionSizePriceRequest>
{
    public UpdateFunctionSizePriceValidator()
    {
        // FunctionSize.ChangePrice guards this too, but with ArgumentException, which the exception handler maps to 500.
        RuleFor(x => x.PricePerHour)
            .GreaterThan(0m)
            .WithMessage("pricePerHour must be greater than 0");
    }
}
