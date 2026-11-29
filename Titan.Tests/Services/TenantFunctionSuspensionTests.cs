using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Billing.TenantActivation;
using Titan.Application.Commands.Billing.TenantActivation.Contracts;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Commands.Platform.Tenant.Contracts;
using Titan.Application.Options;
using Titan.Application.Services.Compute.Function;
using Titan.Application.Services.Networking.Network;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.Tenant;
using Titan.Domain.Repositories;
using Titan.Domain.Services;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

// A suspended tenant's functions stop serving and their schedules stop; Active again puts them back
// (titan-ops architecture/tenancy-and-admin.md#tenant-isolation): the admin's status change asks a suspend or a resume
// of every function not deleted, in the save that changes the tenant, and the end of a function's deploy, delete or
// suspension asks the one held back.
public class TenantFunctionSuspensionTests
{
    private readonly Mock<ITenantRepository> _tenants = new();
    private readonly Mock<IWalletRepository> _wallets = new();
    private readonly Mock<IProviderCommandQueue> _commands = new();
    private readonly FakeFunctionRepository _functions = new();
    private readonly List<string> _order = [];
    private readonly List<(Guid FunctionId, Guid RequestId, bool Suspend)> _enqueued = [];
    private readonly Tenant _tenant = Tenant.CreatePending("acme", "owner-1");

    public TenantFunctionSuspensionTests()
    {
        _tenants.Setup(r => r.FindByIdForUpdateAsync(_tenant.Id, It.IsAny<CancellationToken>()))
            .Callback(() => _order.Add("tenant.lock")).ReturnsAsync(_tenant);
        _tenants.Setup(r => r.SaveAsync(It.IsAny<CancellationToken>())).Callback(() => _order.Add("save")).Returns(Task.CompletedTask);
        _wallets.Setup(w => w.SaveChangesAsync(It.IsAny<CancellationToken>())).Callback(() => _order.Add("save")).Returns(Task.CompletedTask);
        _commands.SetReturnsDefault(Task.CompletedTask);
        _commands.Setup(c => c.EnqueueFunctionSuspensionAsync(It.IsAny<Function>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback((Function f, Guid requestId, CancellationToken _) =>
            {
                _order.Add("enqueue");
                _enqueued.Add((f.Id, requestId, f.SuspensionSent));
            })
            .Returns(Task.CompletedTask);
        new TenantActivation(_wallets.Object).ActivateAsync(_tenant, "VND").GetAwaiter().GetResult();
    }

    private TenantFunctionSuspension Suspension() => new(_functions, _commands.Object);

    private UpdateTenantStatusCommandHandler SuspendHandler() => new(_tenants.Object, Suspension());

    private ActivateTenantCommandHandler ActivateHandler() => new(_tenants.Object, _wallets.Object,
        new TenantActivation(_wallets.Object), NoDefaultNetwork(), Suspension());

    // No cluster configured, so it gives no network: this file is about the functions.
    private static DefaultNetwork NoDefaultNetwork() => new(
        Mock.Of<INetworkRepository>(), new NetworkRoutes(Mock.Of<IClusterIpv6RouteRepository>()), new ClusterOptions(),
        Mock.Of<IProviderCommandQueue>(), Mock.Of<IActivityRecorder>(), NullLogger<DefaultNetwork>.Instance);

    private EndFunctionRequestCommandHandler End() => new(_functions, _commands.Object);

    private Function OnTheCluster()
    {
        Function function = TestFunctions.AFunction(_tenant.Id);
        function.Running();
        _functions.Rows.Add(function);
        return function;
    }

    [Fact]
    public async Task Suspend_LocksTheTenant_AndAsksASuspendOfEachFunctionOnTheCluster_BeforeTheOneSave()
    {
        Function first = OnTheCluster();
        Function second = OnTheCluster();
        Function neverDeployed = TestFunctions.AFunction(_tenant.Id);
        _functions.Rows.Add(neverDeployed);
        Function ofAnotherTenant = TestFunctions.AFunction();
        ofAnotherTenant.Running();
        _functions.Rows.Add(ofAnotherTenant);

        await SuspendHandler().HandleAsync(new UpdateTenantStatusCommand(_tenant.Id, TenantStatus.Suspended));

        Assert.Equal(TenantStatus.Suspended, _tenant.Status);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), _enqueued.Select(e => e.FunctionId).Order());
        Assert.All(_enqueued, e => Assert.True(e.Suspend));
        Assert.True(neverDeployed.Suspended);
        Assert.False(ofAnotherTenant.Suspended);
        Assert.Equal(["tenant.lock", "enqueue", "enqueue", "save"], _order);
        Assert.Equal([_tenant.Id], _functions.LockedTenants);
    }

    [Fact]
    public async Task Suspend_AsARepeat_AsksNothing()
    {
        OnTheCluster();
        await SuspendHandler().HandleAsync(new UpdateTenantStatusCommand(_tenant.Id, TenantStatus.Suspended));
        _enqueued.Clear();

        await SuspendHandler().HandleAsync(new UpdateTenantStatusCommand(_tenant.Id, TenantStatus.Suspended));

        Assert.Empty(_enqueued);
    }

    [Fact]
    public async Task Active_AfterTheSuspendEnded_AsksAResumeOfEachFunction_BeforeTheOneSave()
    {
        Function function = OnTheCluster();
        await SuspendHandler().HandleAsync(new UpdateTenantStatusCommand(_tenant.Id, TenantStatus.Suspended));
        await End().HandleAsync(new EndFunctionRequestCommand(function.Id, _enqueued[0].RequestId, "Done"));
        _enqueued.Clear();
        _order.Clear();

        await ActivateHandler().HandleAsync(new ActivateTenantCommand(_tenant.Id));

        Assert.Equal(TenantStatus.Active, _tenant.Status);
        Assert.Single(_enqueued);
        Assert.False(_enqueued[0].Suspend);
        Assert.Equal(["tenant.lock", "enqueue", "save"], _order);
    }

    // The resume asked while the suspend still waits goes once the suspend ended, from its report.
    [Fact]
    public async Task Active_WhileTheSuspendWaits_IsAskedByTheSuspendsReport()
    {
        Function function = OnTheCluster();
        await SuspendHandler().HandleAsync(new UpdateTenantStatusCommand(_tenant.Id, TenantStatus.Suspended));
        Guid suspend = _enqueued[0].RequestId;
        await ActivateHandler().HandleAsync(new ActivateTenantCommand(_tenant.Id));
        Assert.Single(_enqueued);

        await End().HandleAsync(new EndFunctionRequestCommand(function.Id, suspend, "Done"));

        Assert.Equal(2, _enqueued.Count);
        Assert.False(_enqueued[1].Suspend);
        Assert.Equal(_enqueued[1].RequestId, function.SuspensionOperation.PendingId);
        Assert.Equal(1, _functions.Saves);
    }

    // A deploy that waited when the tenant was suspended: its report asks the suspend, in the same save.
    [Fact]
    public async Task Suspend_WhileADeployWaits_IsAskedByTheDeploysReport()
    {
        Function function = OnTheCluster();
        Guid deploy = function.Deploy(function.WithVersion().Id);
        await SuspendHandler().HandleAsync(new UpdateTenantStatusCommand(_tenant.Id, TenantStatus.Suspended));
        Assert.Empty(_enqueued);

        await End().HandleAsync(new EndFunctionRequestCommand(function.Id, deploy, "Done", TestFunctions.ServiceOf(function)));

        Assert.Single(_enqueued);
        Assert.True(_enqueued[0].Suspend);
        Assert.Equal(FunctionStatus.Active, function.Status);
        Assert.Equal(1, _functions.Saves);
    }

    // The worker sends a report again when its first answer was lost: the operation already ended, so nothing is asked
    // twice.
    [Fact]
    public async Task ADeploysReport_Repeated_AsksTheHeldSuspendOnce()
    {
        Function function = OnTheCluster();
        Guid deploy = function.Deploy(function.WithVersion().Id);
        await SuspendHandler().HandleAsync(new UpdateTenantStatusCommand(_tenant.Id, TenantStatus.Suspended));
        var report = new EndFunctionRequestCommand(function.Id, deploy, "Done", TestFunctions.ServiceOf(function));

        await End().HandleAsync(report);
        await End().HandleAsync(report);

        Assert.Single(_enqueued);
        Assert.Equal(1, _functions.Saves);
    }

    [Fact]
    public async Task ASuspensionsFailedReport_RecordsTheReason_AndAsksNothing()
    {
        Function function = OnTheCluster();
        await SuspendHandler().HandleAsync(new UpdateTenantStatusCommand(_tenant.Id, TenantStatus.Suspended));

        await End().HandleAsync(new EndFunctionRequestCommand(function.Id, _enqueued[0].RequestId, "Failed", Reason: "r", Detail: "d"));

        Assert.Single(_enqueued);
        Assert.Equal("r", function.SuspensionOperation.FailureReason);
        Assert.Null(function.SuspensionOperation.PendingId);
        Assert.Equal(FunctionStatus.Active, function.Status);
    }

    [Fact]
    public async Task AReportOfNoWaitingRequest_ChangesNothing_AndSavesNothing()
    {
        Function function = OnTheCluster();

        await End().HandleAsync(new EndFunctionRequestCommand(function.Id, Guid.NewGuid(), "Done"));

        Assert.Empty(_enqueued);
        Assert.Equal(0, _functions.Saves);
    }
}
