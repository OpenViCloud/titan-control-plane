using System.Globalization;
using FluentValidation.TestHelper;
using Titan.Application.Commands.Billing.TopUp.Contracts;
using Titan.Infrastructure.Endpoints.TopUp;

namespace Titan.Tests.Infrastructure;

// A top-up is whole VND that fits a long: anything else is a 400, not a 500 from the aggregate or a silent cut.
public class RequestTopUpValidatorTests
{
    private readonly RequestTopUpValidator _validator = new();

    [Theory]
    [InlineData("1")]
    [InlineData("50000")]
    [InlineData("50000.0")]
    [InlineData("9223372036854775807")]
    public void AWholeAmount_IsAccepted(string amount)
    {
        _validator.TestValidate(new RequestTopUpCommand(decimal.Parse(amount, CultureInfo.InvariantCulture))).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("0.5")]
    [InlineData("1000.9")]
    [InlineData("9223372036854775808")]
    public void AnAmountThatIsNotAPositiveWholeLong_IsRejected(string amount)
    {
        _validator.TestValidate(new RequestTopUpCommand(decimal.Parse(amount, CultureInfo.InvariantCulture))).ShouldHaveValidationErrorFor(c => c.Amount);
    }
}
