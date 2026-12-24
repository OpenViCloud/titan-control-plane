using FastEndpoints;
using FluentValidation;
using Titan.Domain.Aggregates.Function;

namespace Titan.Infrastructure.Endpoints.Function;

// Only the shape of the body: the name rules are the Domain's (CustomHostname.Parse), which answers 422.
public class AddFunctionHostnameValidator : Validator<AddFunctionHostnameBody>
{
    public AddFunctionHostnameValidator()
    {
        // One more than the longest name: the trailing dot the domain drops.
        RuleFor(x => x.Hostname).NotEmpty().MaximumLength(CustomHostname.MaxLength + 1);
    }
}
