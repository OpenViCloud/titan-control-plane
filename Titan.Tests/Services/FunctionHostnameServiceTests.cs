using Microsoft.Extensions.Options;
using Moq;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Exceptions;
using Titan.Application.Options;
using Titan.Application.Queries.Compute.Function;
using Titan.Application.Queries.Compute.Function.Contracts;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

// A function's custom hostnames at the handler (titan-ops features/ovc-function/design.md#function-custom-domain): add
// with the name rules, the tenant's count and Titan's uniqueness; delete; the worker's report and observation; the reads;
// the expiry job. The fake repository hands out the same objects to every read.
public class FunctionHostnameServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Mock<ICurrentUser> _currentUser = new();
    private readonly Mock<IProviderCommandQueue> _commands = new();
    private readonly FakeFunctionRepository _repo = new();
    private readonly IOptions<FunctionUrlOptions> _url = Options.Create(new FunctionUrlOptions { Domain = "ovc-run.com" });

    public FunctionHostnameServiceTests()
    {
        _currentUser.Setup(u => u.TenantId).Returns(_tenantId);
        _commands.SetReturnsDefault(Task.CompletedTask);
    }

    private Function Deployed(Guid? tenantId = null)
    {
        Function function = TestFunctions.AFunction(tenantId ?? _tenantId);
        function.Running();
        _repo.Rows.Add(function);
        return function;
    }

    private AddFunctionHostnameCommandHandler Add() => new(_repo, _currentUser.Object, _commands.Object);

    private Task<AddFunctionHostnameCommandResult> AddAsync(Function function, string hostname) =>
        Add().HandleAsync(new AddFunctionHostnameCommand(function.Id, hostname));

    private static FunctionHostname Only(Function function, Guid id) => function.Hostnames.Single(h => h.Id == id);

    private static void Rest(Function function, Guid hostnameId, FunctionHostnameStatus state)
    {
        FunctionHostname hostname = Only(function, hostnameId);
        function.HostnameCreateSucceeded(hostnameId, hostname.Operation.PendingId!.Value, state);
    }

    // ---- add

    [Fact]
    public async Task Add_RecordsTheHostnameCreating_AndAsksItsCreateInTheSameSave()
    {
        Function function = Deployed();

        AddFunctionHostnameCommandResult result = await AddAsync(function, "API.Example.com.");

        FunctionHostname hostname = Only(function, result.HostnameId);
        Assert.Equal("api.example.com", hostname.Hostname.Value);
        Assert.Equal(FunctionHostnameStatus.Creating, hostname.Status);
        Assert.Equal(1, _repo.Saves);
        Assert.Contains(_tenantId, _repo.LockedTenants);
        _commands.Verify(q => q.EnqueueFunctionHostnameCreateAsync(function, hostname, hostname.Operation.PendingId!.Value,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Add_ABadName_Is422_AndWritesNothing()
    {
        Function function = Deployed();

        var error = await Assert.ThrowsAsync<BusinessException>(() => AddAsync(function, "x.ovc-run.com"));

        Assert.Equal("INVALID_FUNCTION_HOSTNAME", error.Code);
        Assert.Empty(function.Hostnames);
        Assert.Equal(0, _repo.Saves);
    }

    [Fact]
    public async Task Add_ANameAnotherTenantHolds_Is409_ButADeletedOneIsFree()
    {
        Function other = Deployed(Guid.NewGuid());
        Guid held = await AddAsOther(other, "api.example.com");
        Function mine = Deployed();

        var error = await Assert.ThrowsAsync<ConflictException>(() => AddAsync(mine, "api.example.com"));
        Assert.Equal("FUNCTION_HOSTNAME_TAKEN", error.Code);

        Rest(other, held, FunctionHostnameStatus.Active);
        Guid removeId = other.DeleteHostname(held);
        other.HostnameDeleteSucceeded(held, removeId);
        await AddAsync(mine, "api.example.com");
        Assert.Single(mine.Hostnames);
    }

    private async Task<Guid> AddAsOther(Function function, string hostname)
    {
        var user = new Mock<ICurrentUser>();
        user.Setup(u => u.TenantId).Returns(function.TenantId);
        var result = await new AddFunctionHostnameCommandHandler(_repo, user.Object, _commands.Object)
            .HandleAsync(new AddFunctionHostnameCommand(function.Id, hostname));
        return result.HostnameId;
    }

    [Fact]
    public async Task Add_TheSixthOfTheTenant_OverItsFunctions_Is422_AndADeletingOneDoesNotCount()
    {
        Function first = Deployed();
        Function second = Deployed();
        Guid[] ids = new Guid[5];
        for (int i = 0; i < 5; i++)
        {
            ids[i] = (await AddAsync(i < 3 ? first : second, $"h{i}.example.com")).HostnameId;
        }
        Deployed(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<BusinessException>(() => AddAsync(second, "h5.example.com"));
        Assert.Equal("FUNCTION_HOSTNAME_QUOTA_EXCEEDED", error.Code);

        Rest(first, ids[0], FunctionHostnameStatus.WaitingForDns);
        first.DeleteHostname(ids[0]);
        await AddAsync(second, "h5.example.com");
    }

    [Fact]
    public async Task Add_ToAFunctionNeverDeployed_Is422_AndOfAnotherTenant_Is404()
    {
        Function never = TestFunctions.AFunction(_tenantId);
        _repo.Rows.Add(never);
        Assert.Equal("INVALID_STATUS", (await Assert.ThrowsAsync<BusinessException>(() => AddAsync(never, "a.example.com"))).Code);

        Function foreign = Deployed(Guid.NewGuid());
        Assert.Equal("FUNCTION_NOT_FOUND", (await Assert.ThrowsAsync<NotFoundException>(() => AddAsync(foreign, "a.example.com"))).Code);
    }

    [Fact]
    public async Task Add_ToADeletedFunction_Is422()
    {
        Function function = Deployed();
        function.DeleteSucceeded(function.Delete()!.OperationId);

        var error = await Assert.ThrowsAsync<BusinessException>(() => AddAsync(function, "a.example.com"));

        Assert.Equal("INVALID_STATUS", error.Code);
    }

    // ---- delete

    private DeleteFunctionHostnameCommandHandler Delete() => new(_repo, _currentUser.Object, _commands.Object);

    [Fact]
    public async Task Delete_AsksTheRemove_AndARepeatSendsNothing()
    {
        Function function = Deployed();
        Guid id = (await AddAsync(function, "api.example.com")).HostnameId;
        Rest(function, id, FunctionHostnameStatus.Active);

        await Delete().HandleAsync(new DeleteFunctionHostnameCommand(function.Id, id));
        await Delete().HandleAsync(new DeleteFunctionHostnameCommand(function.Id, id));

        FunctionHostname hostname = Only(function, id);
        Assert.Equal(FunctionHostnameStatus.Deleting, hostname.Status);
        Assert.Contains(function.Id, _repo.Locked);
        _commands.Verify(q => q.EnqueueFunctionHostnameDeleteAsync(function, hostname, hostname.Operation.PendingId!.Value,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_AHostnameOfAnotherFunction_Is404()
    {
        Function function = Deployed();
        Function other = Deployed();
        Guid id = (await AddAsync(other, "api.example.com")).HostnameId;

        var error = await Assert.ThrowsAsync<NotFoundException>(() =>
            Delete().HandleAsync(new DeleteFunctionHostnameCommand(function.Id, id)));

        Assert.Equal("FUNCTION_HOSTNAME_NOT_FOUND", error.Code);
    }

    // ---- the worker's report and observation

    private EndFunctionHostnameRequestCommandHandler End() => new(_repo);
    private ObserveFunctionHostnameCommandHandler Observe() => new(_repo);

    [Fact]
    public async Task End_DoneOfTheAdd_RestsInTheStateRead_AndOfTheDelete_DeletesIt()
    {
        Function function = Deployed();
        Guid id = (await AddAsync(function, "api.example.com")).HostnameId;
        FunctionHostname hostname = Only(function, id);

        await End().HandleAsync(new EndFunctionHostnameRequestCommand(function.Id, id, hostname.Operation.PendingId!.Value,
            "Done", "WaitingForDns", null, null));
        Assert.Equal(FunctionHostnameStatus.WaitingForDns, hostname.Status);

        await Delete().HandleAsync(new DeleteFunctionHostnameCommand(function.Id, id));
        await End().HandleAsync(new EndFunctionHostnameRequestCommand(function.Id, id, hostname.Operation.PendingId!.Value,
            "Done", null, null, null));
        Assert.Equal(FunctionHostnameStatus.Deleted, hostname.Status);
    }

    [Fact]
    public async Task End_FailedOfTheAdd_IsFailedWithTheReason_AndAForeignRequestChangesNothing()
    {
        Function function = Deployed();
        Guid id = (await AddAsync(function, "api.example.com")).HostnameId;
        FunctionHostname hostname = Only(function, id);
        int saves = _repo.Saves;

        await End().HandleAsync(new EndFunctionHostnameRequestCommand(function.Id, id, Guid.NewGuid(), "Done", "Active", null, null));
        Assert.Equal(FunctionHostnameStatus.Creating, hostname.Status);
        Assert.Equal(saves, _repo.Saves);

        await End().HandleAsync(new EndFunctionHostnameRequestCommand(function.Id, id, hostname.Operation.PendingId!.Value,
            "Failed", null, "CloudflareRefused", "raw"));
        Assert.Equal(FunctionHostnameStatus.Failed, hostname.Status);
        Assert.Equal("CloudflareRefused", hostname.Operation.FailureReason);
    }

    [Theory]
    [InlineData("Deleted")]
    [InlineData("active")]
    [InlineData("pending")]
    public async Task End_AStateTheWorkerDoesNotRead_Is400(string state)
    {
        Function function = Deployed();
        Guid id = (await AddAsync(function, "api.example.com")).HostnameId;

        var error = await Assert.ThrowsAsync<BadRequestException>(() => End().HandleAsync(new EndFunctionHostnameRequestCommand(
            function.Id, id, Only(function, id).Operation.PendingId!.Value, "Done", state, null, null)));

        Assert.Equal("INVALID_STATUS", error.Code);
    }

    [Fact]
    public async Task Observe_MovesTheHostnameAtRest_AndNotFoundWhenItIsGone()
    {
        Function function = Deployed();
        Guid id = (await AddAsync(function, "api.example.com")).HostnameId;
        Rest(function, id, FunctionHostnameStatus.WaitingForDns);

        await Observe().HandleAsync(new ObserveFunctionHostnameCommand(function.Id, id, true, "Active"));
        Assert.Equal(FunctionHostnameStatus.Active, Only(function, id).Status);

        await Observe().HandleAsync(new ObserveFunctionHostnameCommand(function.Id, id, false, null));
        Assert.Equal(FunctionHostnameStatus.NotFound, Only(function, id).Status);
    }

    [Fact]
    public async Task ReportAndObservation_OfAnUnknownFunctionOrHostname_Are404()
    {
        Function function = Deployed();

        Assert.Equal("FUNCTION_NOT_FOUND", (await Assert.ThrowsAsync<NotFoundException>(() =>
            Observe().HandleAsync(new ObserveFunctionHostnameCommand(Guid.NewGuid(), Guid.NewGuid(), true, "Active")))).Code);
        Assert.Equal("FUNCTION_HOSTNAME_NOT_FOUND", (await Assert.ThrowsAsync<NotFoundException>(() =>
            End().HandleAsync(new EndFunctionHostnameRequestCommand(function.Id, Guid.NewGuid(), Guid.NewGuid(), "Done", null, null, null)))).Code);
    }

    // ---- reads

    [Fact]
    public async Task List_ShowsTheHostnamesNotDeleted_WithTheNameToPointTheCnameAt()
    {
        Function function = Deployed();
        Guid kept = (await AddAsync(function, "api.example.com")).HostnameId;
        Guid gone = (await AddAsync(function, "old.example.com")).HostnameId;
        Rest(function, gone, FunctionHostnameStatus.Active);
        function.HostnameDeleteSucceeded(gone, function.DeleteHostname(gone));

        List<FunctionHostnameQueryResult> rows = await new ListFunctionHostnamesQueryHandler(_repo, _currentUser.Object, _url)
            .HandleAsync(new ListFunctionHostnamesQuery(function.Id));

        FunctionHostnameQueryResult row = Assert.Single(rows);
        Assert.Equal((kept, "api.example.com", FunctionHostnameStatus.Creating, "domains.ovc-run.com"),
            (row.Id, row.Hostname, row.Status, row.CnameTarget));
    }

    [Fact]
    public async Task List_WithoutAFunctionDomain_HasNoCnameTarget_AndOfAnotherTenant_Is404()
    {
        Function function = Deployed();
        await AddAsync(function, "api.example.com");
        var handler = new ListFunctionHostnamesQueryHandler(_repo, _currentUser.Object, Options.Create(new FunctionUrlOptions()));

        Assert.Null(Assert.Single(await handler.HandleAsync(new ListFunctionHostnamesQuery(function.Id))).CnameTarget);

        Function foreign = Deployed(Guid.NewGuid());
        await Assert.ThrowsAsync<NotFoundException>(() => handler.HandleAsync(new ListFunctionHostnamesQuery(foreign.Id)));
    }

    [Fact]
    public async Task Reconcilable_FunctionsCarryTheirHostnames_NotDeletedNorFailed_WithTheStateLastKnown()
    {
        Function function = Deployed();
        Guid waiting = (await AddAsync(function, "api.example.com")).HostnameId;
        Rest(function, waiting, FunctionHostnameStatus.WaitingForDns);
        Guid failed = (await AddAsync(function, "bad.example.com")).HostnameId;
        function.HostnameCreateFailed(failed, Only(function, failed).Operation.PendingId!.Value, null, "x", null);
        Guid adding = (await AddAsync(function, "new.example.com")).HostnameId;
        Guid gone = (await AddAsync(function, "old.example.com")).HostnameId;
        Rest(function, gone, FunctionHostnameStatus.Active);
        function.HostnameDeleteSucceeded(gone, function.DeleteHostname(gone));

        List<ReconcilableFunctionQueryResult> rows = await new ListReconcilableFunctionsQueryHandler(_repo)
            .HandleAsync(new ListReconcilableFunctionsQuery(TestFunctions.Cluster));

        List<ReconcilableFunctionHostnameQueryResult> hostnames = Assert.Single(rows).Hostnames;
        Assert.Equal(new[] { adding, waiting }.Order(), hostnames.Select(h => h.Id).Order());
        Assert.Equal(("api.example.com", "WaitingForDns"),
            (hostnames.Single(h => h.Id == waiting).Hostname, hostnames.Single(h => h.Id == waiting).CurrentState));
        Assert.Null(hostnames.Single(h => h.Id == adding).CurrentState);
    }

    // ---- function delete

    [Fact]
    public async Task FunctionDelete_ThatTheHostnameWaitsOn_Is422()
    {
        Function function = Deployed();
        await AddAsync(function, "api.example.com");

        var error = await Assert.ThrowsAsync<BusinessException>(() =>
            new DeleteFunctionCommandHandler(_repo, _currentUser.Object, _commands.Object).HandleAsync(new DeleteFunctionCommand(function.Id)));

        Assert.Equal("INVALID_STATUS", error.Code);
    }

    // ---- expiry

    [Fact]
    public async Task Expire_DeletesEveryHostnameNeverActiveForSevenDays_AsTheCustomerWould()
    {
        Function function = Deployed();
        Guid old = (await AddAsync(function, "old.example.com")).HostnameId;
        Rest(function, old, FunctionHostnameStatus.WaitingForDns);
        Guid active = (await AddAsync(function, "live.example.com")).HostnameId;
        Rest(function, active, FunctionHostnameStatus.Active);
        DateTimeOffset week = Only(function, old).CreatedAt + Function.HostnamesExpireUnactivatedAfter;

        int expired = await new ExpireFunctionHostnamesCommandHandler(_repo, _commands.Object, new FixedClock(week))
            .HandleAsync(new ExpireFunctionHostnamesCommand());

        Assert.Equal(1, expired);
        Assert.Equal(FunctionHostnameStatus.Deleting, Only(function, old).Status);
        Assert.Equal(FunctionHostnameStatus.Active, Only(function, active).Status);
        _commands.Verify(q => q.EnqueueFunctionHostnameDeleteAsync(function, Only(function, old), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Expire_BeforeSevenDays_LeavesTheHostname()
    {
        Function function = Deployed();
        Guid id = (await AddAsync(function, "old.example.com")).HostnameId;
        Rest(function, id, FunctionHostnameStatus.WaitingForDns);
        DateTimeOffset almost = Only(function, id).CreatedAt + Function.HostnamesExpireUnactivatedAfter - TimeSpan.FromSeconds(1);

        int expired = await new ExpireFunctionHostnamesCommandHandler(_repo, _commands.Object, new FixedClock(almost))
            .HandleAsync(new ExpireFunctionHostnamesCommand());

        Assert.Equal(0, expired);
        Assert.Equal(FunctionHostnameStatus.WaitingForDns, Only(function, id).Status);
    }

    [Fact]
    public async Task Expire_RunTwice_SendsOneRemove()
    {
        Function function = Deployed();
        Guid id = (await AddAsync(function, "old.example.com")).HostnameId;
        Rest(function, id, FunctionHostnameStatus.WaitingForDns);
        var job = new ExpireFunctionHostnamesCommandHandler(_repo, _commands.Object,
            new FixedClock(Only(function, id).CreatedAt + Function.HostnamesExpireUnactivatedAfter));

        await job.HandleAsync(new ExpireFunctionHostnamesCommand());
        await job.HandleAsync(new ExpireFunctionHostnamesCommand());

        _commands.Verify(q => q.EnqueueFunctionHostnameDeleteAsync(It.IsAny<Function>(), It.IsAny<FunctionHostname>(), It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
