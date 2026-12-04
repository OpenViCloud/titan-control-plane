using Titan.Domain.Aggregates.Function;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Tests.Domain;

// The instances a function keeps running and the ceiling it grows to are a version's own configuration, and the tenant's
// total of the first is capped (titan-ops features/ovc-function/design.md#function-limits).
public class FunctionInstancesTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(10, true)]
    [InlineData(0, false)]
    [InlineData(11, false)]
    [InlineData(-1, false)]
    public void AMaxInstances_IsOneToTen(int max, bool expected) => Assert.Equal(expected, FunctionAggregate.IsAMaxInstances(max));

    [Theory]
    [InlineData(0, 10, true)]
    [InlineData(9, 10, true)]
    [InlineData(0, 1, true)]
    [InlineData(10, 10, false)]
    [InlineData(1, 1, false)]
    [InlineData(0, 0, false)]
    [InlineData(5, 3, false)]
    [InlineData(-1, 10, false)]
    public void AMinInstances_IsZeroUpToBelowTheMax(int min, int max, bool expected) =>
        Assert.Equal(expected, FunctionAggregate.IsAMinInstances(min, max));

    [Fact]
    public void TheDefaults_AreNoneKeptAndTheCeilingOfTen_AndTheTotalCeilingIsTen()
    {
        Assert.Equal(0, FunctionAggregate.DefaultMinInstances);
        Assert.Equal(10, FunctionAggregate.DefaultMaxInstances);
        Assert.Equal(10, FunctionAggregate.MaxTotalMinInstances);
    }

    [Fact]
    public void AVersion_CarriesTheMinAndMaxOfItsSpec_AndASpecWithNoneIsZeroAndTen()
    {
        FunctionAggregate function = TestFunctions.AFunction();

        FunctionVersion plain = function.AddVersion(TestFunctions.Spec(function));
        FunctionVersion keeping = function.AddVersion(TestFunctions.Spec(function, minInstances: 3, maxInstances: 7));

        Assert.Equal((0, 10), (plain.MinInstances, plain.MaxInstances));
        Assert.Equal((3, 7), (keeping.MinInstances, keeping.MaxInstances));
    }

    private static FunctionAggregate Running(int min)
    {
        FunctionAggregate function = TestFunctions.AFunction();
        function.Running(function.AddVersion(TestFunctions.Spec(function, minInstances: min)));
        return function;
    }

    [Fact]
    public void TheTotal_IsTheMinOfEachFunctionsRunningVersion_WithTheDeployingFunctionsNewVersionInPlaceOfItsOwn()
    {
        FunctionAggregate a = Running(2), b = Running(3), target = Running(4);
        FunctionVersion next = target.AddVersion(TestFunctions.Spec(target, minInstances: 1));

        int total = FunctionAggregate.TotalMinInstancesWith([a, b, target], target, next);

        Assert.Equal(6, total);
    }

    [Fact]
    public void TheTotal_OfAFunctionDeploying_CountsTheVersionItDeploys()
    {
        FunctionAggregate deploying = Running(1);
        FunctionVersion going = deploying.AddVersion(TestFunctions.Spec(deploying, minInstances: 5));
        deploying.Deploy(going.Id);
        FunctionAggregate target = TestFunctions.AFunction();
        FunctionVersion version = target.AddVersion(TestFunctions.Spec(target, minInstances: 2));

        Assert.Equal(7, FunctionAggregate.TotalMinInstancesWith([deploying, target], target, version));
    }

    [Fact]
    public void ADeletedFunction_HoldsNone_ThoughItKeepsItsRunningVersion()
    {
        FunctionAggregate function = Running(5);
        function.DeleteSucceeded(function.Delete()!.OperationId);

        Assert.NotNull(function.RunningVersionId);
        Assert.Equal(0, function.MinInstancesHeld);
    }

    [Fact]
    public void TheTotal_OfAFunctionWithNoVersionRunningOrDeploying_IsZero()
    {
        FunctionAggregate idle = TestFunctions.AFunction();
        idle.AddVersion(TestFunctions.Spec(idle, minInstances: 9));
        FunctionAggregate target = TestFunctions.AFunction();
        FunctionVersion version = target.AddVersion(TestFunctions.Spec(target, minInstances: 2));

        Assert.Equal(2, FunctionAggregate.TotalMinInstancesWith([idle, target], target, version));
    }
}
