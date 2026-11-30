using Moq;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Exceptions;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;
using Titan.Infrastructure.Endpoints.Function;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

// The key that locks a function's URL, at the handler (titan-ops features/ovc-function/design.md#function-url): a change
// reaches the cluster as a deploy of the running version, enqueued before the save, and is refused before anything is
// sent when it cannot be.
public class FunctionKeyServiceTests
{
    private static readonly string Key = "ovcf_" + new string('k', 43);
    private static readonly string OtherKey = "ovcf_" + new string('o', 43);

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Mock<ICurrentUser> _currentUser = new();
    private readonly Mock<IProviderCommandQueue> _commands = new();
    private readonly FakeFunctionRepository _repo = new();

    public FunctionKeyServiceTests()
    {
        _currentUser.Setup(u => u.TenantId).Returns(_tenantId);
        _commands.SetReturnsDefault(Task.CompletedTask);
    }

    private SetFunctionKeyCommandHandler Set() => new(_repo, _currentUser.Object, _commands.Object);

    private RemoveFunctionKeyCommandHandler Remove() => new(_repo, _currentUser.Object, _commands.Object);

    private Function Running(bool runtimeChecksKey = true)
    {
        Function function = TestFunctions.AFunction(_tenantId);
        function.Running(runtimeChecksKey: runtimeChecksKey);
        _repo.Rows.Add(function);
        return function;
    }

    private void VerifyDeploys(Times times) =>
        _commands.Verify(q => q.EnqueueFunctionDeployAsync(It.IsAny<Function>(), It.IsAny<FunctionVersion>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task Set_OnARunningFunction_EnqueuesTheDeployOfTheRunningVersion_BeforeTheSave_AndAnswersTheGeneration()
    {
        Function function = Running();
        FunctionVersion running = function.Versions.Single();
        int savesWhenEnqueued = -1;
        _commands.Setup(q => q.EnqueueFunctionDeployAsync(function, running, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => savesWhenEnqueued = _repo.Saves).Returns(Task.CompletedTask);

        SetFunctionKeyCommandResult result = await Set().HandleAsync(new SetFunctionKeyCommand(function.Id, Key));

        Assert.Equal(1, result.Version);
        Assert.Equal(FunctionStatus.Deploying, function.Status);
        Assert.Equal(running.Id, function.DeployingVersionId);
        Assert.Equal(new FunctionKey(1, FunctionKeySecret.HashOf(Key)), function.KeyForDeploy);
        _commands.Verify(q => q.EnqueueFunctionDeployAsync(function, running, function.Operation.PendingId!.Value,
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(0, savesWhenEnqueued);
        Assert.Equal(1, _repo.Saves);
        Assert.Equal([function.Id], _repo.Locked);
    }

    [Fact]
    public async Task Set_StoresOnlyTheHash_TheKeyIsNowhereInTheAggregate()
    {
        Function function = Running();

        await Set().HandleAsync(new SetFunctionKeyCommand(function.Id, Key));

        Assert.Equal(FunctionKeySecret.HashOf(Key), function.KeyForDeploy!.Sha256);
        Assert.Equal(64, function.KeyForDeploy.Sha256!.Length);
        Assert.DoesNotContain(Key, new SetFunctionKeyCommand(function.Id, Key).ToString());
        Assert.DoesNotContain(Key, new SetFunctionKeyBody(Key).ToString());
    }

    [Fact]
    public async Task Set_OnAFunctionNothingRuns_IsMadeAtOnce_WithNoCommand()
    {
        Function function = TestFunctions.AFunction(_tenantId);
        _repo.Rows.Add(function);

        SetFunctionKeyCommandResult result = await Set().HandleAsync(new SetFunctionKeyCommand(function.Id, Key));

        Assert.Equal(1, result.Version);
        Assert.True(function.HasKey);
        VerifyDeploys(Times.Never());
        Assert.Equal(1, _repo.Saves);
    }

    [Fact]
    public async Task Set_AgainWithTheSameKey_OrWhileItsDeployWaits_AnswersTheSameGeneration_AndSendsNothingMore()
    {
        Function function = Running();
        SetFunctionKeyCommandResult first = await Set().HandleAsync(new SetFunctionKeyCommand(function.Id, Key));

        SetFunctionKeyCommandResult repeat = await Set().HandleAsync(new SetFunctionKeyCommand(function.Id, Key));

        Assert.Equal(first.Version, repeat.Version);
        VerifyDeploys(Times.Once());
    }

    [Fact]
    public async Task Set_WhenTheRunningVersionsRuntimeDoesNotCheckAKey_IsRefused_AndNothingIsSentOrSaved()
    {
        Function function = Running(runtimeChecksKey: false);

        var e = await Assert.ThrowsAsync<BusinessException>(() => Set().HandleAsync(new SetFunctionKeyCommand(function.Id, Key)));

        Assert.Equal("FUNCTION_KEY_UNSUPPORTED", e.Code);
        VerifyDeploys(Times.Never());
        Assert.Equal(0, _repo.Saves);
        Assert.Equal(FunctionStatus.Active, function.Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ovcf_short")]
    [InlineData("ovc_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Set_AKeyThatIsNotOvcfAnd43Characters_IsRefused_BeforeTheFunctionIsRead(string key)
    {
        Function function = Running();

        var e = await Assert.ThrowsAsync<BadRequestException>(() => Set().HandleAsync(new SetFunctionKeyCommand(function.Id, key)));

        Assert.Equal("VALIDATION_ERROR", e.Code);
        Assert.Empty(_repo.Locked);
        VerifyDeploys(Times.Never());
    }

    [Fact]
    public async Task SetAndRemove_OfAnotherTenantsFunction_Are404()
    {
        Function other = TestFunctions.AFunction(Guid.NewGuid());
        other.Running();
        _repo.Rows.Add(other);

        Assert.Equal("FUNCTION_NOT_FOUND", (await Assert.ThrowsAsync<NotFoundException>(() => Set().HandleAsync(new SetFunctionKeyCommand(other.Id, Key)))).Code);
        Assert.Equal("FUNCTION_NOT_FOUND", (await Assert.ThrowsAsync<NotFoundException>(() => Remove().HandleAsync(new RemoveFunctionKeyCommand(other.Id)))).Code);
        VerifyDeploys(Times.Never());
    }

    [Fact]
    public async Task Remove_OnAKeyedFunction_EnqueuesTheDeployWithoutAKey_AndWithoutAKeyIsARepeat()
    {
        Function function = Running();
        await Set().HandleAsync(new SetFunctionKeyCommand(function.Id, Key));
        function.DeploySucceeded(function.Operation.PendingId!.Value, TestFunctions.ServiceOf(function));
        _commands.Invocations.Clear();

        await Remove().HandleAsync(new RemoveFunctionKeyCommand(function.Id));

        Assert.Equal(new FunctionKey(2, null), function.KeyForDeploy);
        VerifyDeploys(Times.Once());

        await Remove().HandleAsync(new RemoveFunctionKeyCommand(function.Id));
        VerifyDeploys(Times.Once());
    }

    [Fact]
    public async Task Remove_WithoutAKey_SendsNothing_AndSavesNothing()
    {
        Function function = Running();

        await Remove().HandleAsync(new RemoveFunctionKeyCommand(function.Id));

        VerifyDeploys(Times.Never());
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Set_WhileAnotherKeyIsLive_AsksTheNextGeneration()
    {
        Function function = Running();
        await Set().HandleAsync(new SetFunctionKeyCommand(function.Id, Key));
        function.DeploySucceeded(function.Operation.PendingId!.Value, TestFunctions.ServiceOf(function));

        SetFunctionKeyCommandResult result = await Set().HandleAsync(new SetFunctionKeyCommand(function.Id, OtherKey));

        Assert.Equal(2, result.Version);
        VerifyDeploys(Times.Exactly(2));
    }
}
