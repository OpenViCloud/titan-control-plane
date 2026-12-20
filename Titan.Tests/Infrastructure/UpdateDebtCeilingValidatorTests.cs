using System.Globalization;
using FluentValidation.TestHelper;
using Titan.Infrastructure.Endpoints.Tenant;

namespace Titan.Tests.Infrastructure;

// A debt ceiling is whole VND that fits a long, zero included.
public class UpdateDebtCeilingValidatorTests
{
    private readonly UpdateDebtCeilingValidator _validator = new();

    [Theory]
    [InlineData("0")]
    [InlineData("500000")]
    [InlineData("9223372036854775807")]
    public void AWholeCeiling_IsAccepted(string ceiling)
    {
        _validator.TestValidate(new UpdateDebtCeilingRequest(decimal.Parse(ceiling, CultureInfo.InvariantCulture))).ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("0.5")]
    [InlineData("9223372036854775808")]
    public void ACeilingThatIsNotANonNegativeWholeLong_IsRejected(string ceiling)
    {
        _validator.TestValidate(new UpdateDebtCeilingRequest(decimal.Parse(ceiling, CultureInfo.InvariantCulture))).ShouldHaveValidationErrorFor(r => r.DebtCeiling);
    }
}
