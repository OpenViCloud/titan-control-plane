using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.FunctionRuntime;
using Titan.Domain.Aggregates.LoadBalancer;
using Titan.Domain.Aggregates.Network;
using Titan.Domain.Aggregates.Vm;
using Titan.Domain.Aggregates.VmTemplate;
using Titan.Domain.Aggregates.Volume;
using Titan.Domain.Values;

namespace Titan.Tests.Domain;

// titan-ops architecture/resource-lifecycle.md#shape: every aggregate on the request shape has a report method per move
// (a Succeeded and a Failed for each operation), its Mark* return nothing, a report with a foreign id changes nothing,
// every lifecycle handler locks the row, and every command payload carries the request id. Reflection and a factory for
// the first three; source text for the last two.
//
// What this is SILENT about: a lock taken by another name, a lock on another row (create locks its network), a payload built outside ProviderCommandQueue, and the
// semantics of the report methods beyond "a foreign id is ignored" (VmStatusTests, VmRequestLifecycleTests, VolumeRequestLifecycleTests,
// NetworkRequestLifecycleTests, VmSnapshotRequestLifecycleTests, LoadBalancerRequestLifecycleTests and
// VmTemplateSyncRequestLifecycleTests and FunctionRuntimeClusterStateMachineTests hold those). A child entity (VolumeSnapshot,
// FirewallRule, VmSnapshot, and the cluster row of a template or of a function runtime) is on the shape with internal
// methods, reached through its root. Every type on the shape keeps its
// one status, which says what the waiting operation asks, and only that operation's id, in an Operation of its own
// (titan-ops features/vm/design.md#vm-status, features/network/design.md#network-operation, features/vm/design.md#vm-snapshot,
// features/volume/design.md#volume-state-is-existence, features/load-balancer/design.md#lb-lifecycle,
// features/catalog/design.md#template-state-is-existence, features/ovc-function/design.md#runtimes): no type keeps a Pending property, and a scan for a type with
// such an Operation finds the same list as the one named here.
public class RequestLifecycleShapeTests
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // Every type on the shape, each kept by name.
    private static readonly Type[] OnTheShape =
        [typeof(Vm), typeof(Network), typeof(FirewallRule), typeof(VmSnapshot), typeof(Volume), typeof(VolumeSnapshot),
            typeof(VmTemplateCluster), typeof(LoadBalancer), typeof(FunctionRuntimeCluster), typeof(Function), typeof(FunctionHostname)];

    // Types that keep a waiting operation's id in an Operation (titan-ops architecture/resource-lifecycle.md#shape).
    private static List<Type> WithAnOperation() =>
        typeof(Vm).Assembly.GetExportedTypes()
            .Where(t => t.IsClass && t.Namespace is not null && t.Namespace.StartsWith("Titan.Domain.Aggregates.", StringComparison.Ordinal)
                        && t.GetProperty("Operation", BindingFlags.Public | BindingFlags.Instance)
                            ?.PropertyType.GetProperty("PendingId", BindingFlags.Public | BindingFlags.Instance) is not null)
            .ToList();

    private static List<Type> OnTheRequestShape() => [.. OnTheShape];

    // Each rollout phase adds its aggregate here, with the factory that builds one waiting on a request.
    private static readonly Dictionary<Type, Func<object>> WaitingOnARequest = new()
    {
        [typeof(Vm)] = () => Vm.Create(TestTenant.WithRoomToSpare().Id, Guid.NewGuid(), "shape", "m", "tpl", "cluster-a", 20),
        [typeof(Volume)] = () => Volume.Create(TestTenant.WithRoomToSpare().Id, "shape", "cluster-a", "std", 10),
        [typeof(VolumeSnapshot)] = () =>
        {
            Volume volume = Volume.Create(TestTenant.WithRoomToSpare().Id, "shape", "cluster-a", "std", 10);
            volume.CreateSucceeded(volume.Operation.PendingId!.Value, "vol-shape", false, null, false);
            return volume.WithSnapshot("shape");
        },
        [typeof(VmSnapshot)] = () =>
        {
            Vm vm = Vm.Create(TestTenant.WithRoomToSpare().Id, Guid.NewGuid(), "shape", "m", "tpl", "cluster-a", 20);
            vm.CreateSucceeded(vm.Operation.PendingId!.Value, "vm-shape", VmStatus.Running, "10.0.0.9", null);
            return vm.WithSnapshot("shape");
        },
        [typeof(Network)] = () => ANetwork(),
        [typeof(LoadBalancer)] = () =>
        {
            const string subnet = "2001:db8:0:9::/64";
            Guid tenantId = TestTenant.WithRoomToSpare().Id;
            Guid networkId = Guid.NewGuid();
            Vm backend = Vm.Create(tenantId, networkId, "shape", "m", "tpl", "cluster-a", 20);
            backend.CreateSucceeded(backend.Operation.PendingId!.Value, "vm-shape", VmStatus.Running, "10.0.0.9", null);
            LoadBalancer lb = LoadBalancer.Create(tenantId, "shape", networkId, "net-shape", subnet, "cluster-a",
                LoadBalancerVip.For(subnet, 1), [new LoadBalancerListenerSpec(LoadBalancerProtocol.TCP, 80, 8080)], [backend]);
            lb.CreateSucceeded(lb.Operation.PendingId!.Value, lb.Vip);
            lb.Update([new LoadBalancerListenerSpec(LoadBalancerProtocol.UDP, 53, 53)], [backend]);
            return lb;
        },
        [typeof(FirewallRule)] = () =>
        {
            Network network = ANetwork();
            network.ReportDone(network.Operation.PendingId!.Value, "net-shape", NetworkStatus.Created, "10.9.0.0/24", "10.9.0.1");
            return network.WithFirewallRule(FirewallDirection.Ingress, FirewallProtocol.TCP, null, FirewallCidr.Parse("10.0.0.0/8"));
        },
        [typeof(VmTemplateCluster)] = () =>
        {
            VmTemplate template = VmTemplate.Create("shape", null, "ubuntu/22.04", 10, "m");
            template.SyncIn("cluster-a");
            return template.Clusters.Single();
        },
        [typeof(FunctionRuntimeCluster)] = () =>
        {
            FunctionRuntime runtime = FunctionRuntime.Create("shape", $"ghcr.io/openvicloud/shape@sha256:{new string('0', 64)}", "amd64", null);
            runtime.SyncIn("fn-a");
            return runtime.Clusters.Single();
        },
        [typeof(Function)] = () => FunctionWaitingFor("DeploySucceeded"),
        [typeof(FunctionHostname)] = () =>
        {
            Function function = TestFunctions.AFunction();
            function.Running();
            Guid id = Guid.NewGuid();
            function.AddHostname(id, CustomHostname.Parse("shape.example.com"));
            return function.Hostnames.Single(h => h.Id == id);
        },
    };

    private static Network ANetwork() =>
        Network.Create(TestTenant.WithRoomToSpare().Id, NetworkName.Parse("shape"), "cluster-a", null, wantsPublicIpv6: false);

    // The intent methods are plain verbs (titan-ops architecture/resource-lifecycle.md#shape).
    private static readonly HashSet<string> IntentVerbs = ["Start", "Stop", "Delete", "Update", "Sync", "SyncIn"];

    [Fact]
    public void EveryAggregateOnTheShape_HasTheFiveMethods_AndIsKnownHere()
    {
        List<Type> shaped = OnTheRequestShape();
        Assert.NotEmpty(shaped);
        Assert.Equal(shaped.OrderBy(t => t.Name), WaitingOnARequest.Keys.OrderBy(t => t.Name));
        Assert.Equal(shaped.OrderBy(t => t.Name), WithAnOperation().OrderBy(t => t.Name));

        var missing = new List<string>();
        foreach (Type type in shaped)
        {
            string[] names = type.GetMethods(Declared).Select(m => m.Name).Distinct().ToArray();
            foreach (string required in RequiredReportsOf(type))
            {
                if (!names.Contains(required)) missing.Add($"{type.Name}.{required}");
            }
            if (!names.Any(n => IntentVerbs.Contains(n))) missing.Add($"{type.Name}.<intent verb>");
        }
        Assert.True(missing.Count == 0, "Aggregates on the request shape without the five methods: " + string.Join(", ", missing));
    }

    // No type keeps a Pending property: the waiting operation's id, the one thing a report is compared with, is in its
    // Operation.
    [Fact]
    public void ATypeNamedWithoutPending_HasNoPendingProperty_AndKeepsTheWaitingOperationsId()
    {
        foreach (Type type in OnTheShape)
        {
            Assert.Null(type.GetProperty("Pending", BindingFlags.Public | BindingFlags.Instance));
            PropertyInfo? operation = type.GetProperty("Operation", BindingFlags.Public | BindingFlags.Instance);
            Assert.True(operation != null, $"{type.Name} keeps no Operation");
            PropertyInfo? id = operation.PropertyType.GetProperty("PendingId", BindingFlags.Public | BindingFlags.Instance);
            Assert.True(id != null, $"{type.Name}.Operation keeps no PendingId");
            Assert.Equal(typeof(Guid?), id.PropertyType);
        }
    }

    [Fact] // a Mark* that returns something is a Mark* that ends a request somewhere
    public void MarkMethods_ReturnNothing()
    {
        var offenders = OnTheRequestShape()
            .SelectMany(t => t.GetMethods(Declared).Where(m => m.Name.StartsWith("Mark", StringComparison.Ordinal)))
            .Where(m => m.ReturnType != typeof(void))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name} returns {m.ReturnType.Name}")
            .ToList();
        Assert.True(offenders.Count == 0, "Mark* must return void (titan-ops architecture/resource-lifecycle.md#shape): " + string.Join(", ", offenders));
    }

    // The VM has one report method per move (titan-ops features/vm/design.md#vm-status); the network, the firewall rule, the
    // VM snapshot, the volume and the volume snapshot have one Succeeded and one Failed move per operation (NetworkReportMoves,
    // VmSnapshotReportMoves, VolumeReportMoves, VolumeSnapshotReportMoves, VmTemplateReportMoves and LoadBalancerReportMoves below).
    private static readonly string[] VmReportMoves =
    [
        "CreateSucceeded", "CreateFailed", "StartSucceeded", "StartFailed",
        "StopSucceeded", "StopFailed", "DeleteSucceeded", "DeleteFailed",
    ];

    // Network and FirewallRule end an operation by its kind too (titan-ops features/network/design.md#network-operation), and
    // so does a function's custom hostname (titan-ops features/ovc-function/design.md#function-custom-domain).
    private static readonly string[] NetworkReportMoves = ["CreateSucceeded", "CreateFailed", "DeleteSucceeded", "DeleteFailed"];

    // A VM snapshot ends its create, revert or delete by the status it waits in (titan-ops features/vm/design.md#vm-snapshot-reports).
    private static readonly string[] VmSnapshotReportMoves =
    [
        "CreateSucceeded", "CreateFailed", "RevertSucceeded", "RevertFailed", "DeleteSucceeded", "DeleteFailed",
    ];

    // A volume ends its create, attach, detach or delete by the status it waits in (titan-ops features/volume/design.md#volume-reports).
    private static readonly string[] VolumeReportMoves =
    [
        "CreateSucceeded", "CreateFailed", "AttachSucceeded", "AttachFailed", "DetachSucceeded", "DetachFailed",
        "DeleteSucceeded", "DeleteFailed",
    ];

    // A volume snapshot ends its create or delete by the status it waits in (titan-ops features/volume/design.md#volume-snapshot).
    private static readonly string[] VolumeSnapshotReportMoves = ["CreateSucceeded", "CreateFailed", "DeleteSucceeded", "DeleteFailed"];

    // A template in a cluster ends its one operation, a sync, by the status it waits in (titan-ops features/catalog/design.md#template-reports).
    private static readonly string[] VmTemplateReportMoves = ["SyncSucceeded", "SyncFailed"];

    // So does a function runtime in a function cluster (titan-ops features/ovc-function/design.md#runtimes).
    private static readonly string[] FunctionRuntimeReportMoves = ["SyncSucceeded", "SyncFailed"];

    // A function ends its deploy or delete by the status it waits in, and its suspend or resume by the request it waits on
    // (titan-ops features/ovc-function/design.md#function-lifecycle).
    private static readonly string[] FunctionReportMoves =
        ["DeploySucceeded", "DeployFailed", "DeleteSucceeded", "DeleteFailed", "SuspensionSucceeded", "SuspensionFailed"];

    // A load balancer ends its create, update or delete by the status it waits in (titan-ops features/load-balancer/design.md#lb-lifecycle).
    private static readonly string[] LoadBalancerReportMoves =
    [
        "CreateSucceeded", "CreateFailed", "UpdateSucceeded", "UpdateFailed", "DeleteSucceeded", "DeleteFailed",
    ];

    private static IEnumerable<string> RequiredReportsOf(Type type)
    {
        if (type == typeof(Vm))
        {
            return [.. VmReportMoves, "MarkObserved", "MarkNotFound"];
        }
        if (type == typeof(Network) || type == typeof(FirewallRule) || type == typeof(FunctionHostname))
        {
            return [.. NetworkReportMoves, "MarkObserved", "MarkNotFound"];
        }
        if (type == typeof(VmSnapshot))
        {
            return [.. VmSnapshotReportMoves, "MarkObserved", "MarkNotFound"];
        }
        if (type == typeof(Volume))
        {
            return [.. VolumeReportMoves, "MarkObserved", "MarkNotFound"];
        }
        if (type == typeof(VolumeSnapshot))
        {
            return [.. VolumeSnapshotReportMoves, "MarkObserved", "MarkNotFound"];
        }
        if (type == typeof(VmTemplateCluster))
        {
            return [.. VmTemplateReportMoves, "MarkObserved", "MarkNotFound"];
        }
        if (type == typeof(LoadBalancer))
        {
            return [.. LoadBalancerReportMoves, "MarkObserved", "MarkNotFound"];
        }
        if (type == typeof(FunctionRuntimeCluster))
        {
            return [.. FunctionRuntimeReportMoves, "MarkObserved", "MarkNotFound"];
        }
        if (type == typeof(Function))
        {
            return [.. FunctionReportMoves, "MarkObserved", "MarkNotFound"];
        }
        throw new InvalidOperationException($"no report moves for {type.Name}: add them with the type");
    }

    // Each VM move run for real on a VM waiting in that move's status: a report naming another operation returns false
    // and leaves every public property as it was.
    [Fact]
    public void EveryVmMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (string move in VmReportMoves)
        {
            Vm vm = VmWaitingFor(move);
            MethodInfo ending = typeof(Vm).GetMethod(move, BindingFlags.Public | BindingFlags.Instance)!;
            object?[] arguments = VmReportArguments(ending, Guid.NewGuid());
            Dictionary<string, object?> before = PublicProperties(vm);

            object? result = ending.Invoke(vm, arguments);

            Assert.Equal(false, result);
            Assert.Equal(before, PublicProperties(vm));
        }
    }

    // Each move of a network and of a rule run for real on one waiting on its create: a report naming another operation
    // returns false and leaves every public property as it was.
    [Fact]
    public void EveryNetworkAndRuleMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (Type type in new[] { typeof(Network), typeof(FirewallRule), typeof(FunctionHostname) })
        {
            foreach (string move in NetworkReportMoves)
            {
                object aggregate = WaitingOnARequest[type]();
                MethodInfo ending = type.GetMethod(move, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
                object?[] arguments = [Guid.NewGuid(), .. ending.GetParameters().Skip(1).Select(ForeignArgument)];
                Dictionary<string, object?> before = PublicProperties(aggregate);

                object? result = ending.Invoke(aggregate, arguments);

                Assert.Equal(false, result);
                Assert.Equal(before, PublicProperties(aggregate));
            }
        }
    }

    // Each move of a VM snapshot run for real on a snapshot waiting in that move's status, so the false comes from the id
    // alone: a report naming another operation returns false and leaves every public property as it was.
    [Fact]
    public void EveryVmSnapshotMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (string move in VmSnapshotReportMoves)
        {
            VmSnapshot snapshot = VmSnapshotWaitingFor(move);
            MethodInfo ending = typeof(VmSnapshot).GetMethod(move, BindingFlags.NonPublic | BindingFlags.Instance)!;
            object?[] arguments = [Guid.NewGuid(), .. ending.GetParameters().Skip(1).Select(ForeignArgument)];
            Dictionary<string, object?> before = PublicProperties(snapshot);

            object? result = ending.Invoke(snapshot, arguments);

            Assert.Equal(false, result);
            Assert.Equal(before, PublicProperties(snapshot));
        }
    }

    private static VmSnapshot VmSnapshotWaitingFor(string move)
    {
        Vm vm = Vm.Create(TestTenant.WithRoomToSpare().Id, Guid.NewGuid(), "shape", "m", "tpl", "cluster-a", 20);
        vm.CreateSucceeded(vm.Operation.PendingId!.Value, "vm-shape", VmStatus.Running, "10.0.0.9", null);
        VmSnapshot snapshot = vm.WithSnapshot("shape");
        if (move.StartsWith("Create", StringComparison.Ordinal))
        {
            return snapshot;
        }
        snapshot.MarkCreated("vm-shape/s1");
        if (move.StartsWith("Revert", StringComparison.Ordinal))
        {
            vm.RevertSnapshot(snapshot.Id, Guid.NewGuid());
        }
        else
        {
            vm.DeleteSnapshot(snapshot.Id, Guid.NewGuid());
        }
        return snapshot;
    }

    // Each volume move run for real on a volume waiting in that move's status: a report naming another operation returns
    // false and leaves every public property as it was.
    [Fact]
    public void EveryVolumeMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (string move in VolumeReportMoves)
        {
            Volume volume = VolumeWaitingFor(move);
            MethodInfo ending = typeof(Volume).GetMethod(move, BindingFlags.Public | BindingFlags.Instance)!;
            object?[] arguments = [Guid.NewGuid(), .. ending.GetParameters().Skip(1).Select(StorageForeignArgument)];
            Dictionary<string, object?> before = PublicProperties(volume);

            object? result = ending.Invoke(volume, arguments);

            Assert.Equal(false, result);
            Assert.Equal(before, PublicProperties(volume));
        }
    }

    // The same for a volume snapshot, whose moves are internal to it and reached through its volume.
    [Fact]
    public void EveryVolumeSnapshotMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (string move in VolumeSnapshotReportMoves)
        {
            VolumeSnapshot snapshot = VolumeSnapshotWaitingFor(move);
            MethodInfo ending = typeof(VolumeSnapshot).GetMethod(move, BindingFlags.NonPublic | BindingFlags.Instance)!;
            object?[] arguments = [Guid.NewGuid(), .. ending.GetParameters().Skip(1).Select(StorageForeignArgument)];
            Dictionary<string, object?> before = PublicProperties(snapshot);

            object? result = ending.Invoke(snapshot, arguments);

            Assert.Equal(false, result);
            Assert.Equal(before, PublicProperties(snapshot));
        }
    }

    // The same for a template in a cluster: its moves are internal to it and reached through its template.
    [Fact]
    public void EveryVmTemplateClusterMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (string move in VmTemplateReportMoves)
        {
            VmTemplateCluster cluster = (VmTemplateCluster)WaitingOnARequest[typeof(VmTemplateCluster)]();
            MethodInfo ending = typeof(VmTemplateCluster).GetMethod(move, BindingFlags.NonPublic | BindingFlags.Instance)!;
            object?[] arguments = [Guid.NewGuid(), .. ending.GetParameters().Skip(1).Select(ForeignArgument)];
            Dictionary<string, object?> before = PublicProperties(cluster);

            object? result = ending.Invoke(cluster, arguments);

            Assert.Equal(false, result);
            Assert.Equal(before, PublicProperties(cluster));
        }
    }

    // The same for a function runtime in a function cluster.
    [Fact]
    public void EveryFunctionRuntimeClusterMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (string move in FunctionRuntimeReportMoves)
        {
            FunctionRuntimeCluster cluster = (FunctionRuntimeCluster)WaitingOnARequest[typeof(FunctionRuntimeCluster)]();
            MethodInfo ending = typeof(FunctionRuntimeCluster).GetMethod(move, BindingFlags.NonPublic | BindingFlags.Instance)!;
            object?[] arguments = [Guid.NewGuid(), .. ending.GetParameters().Skip(1).Select(ForeignArgument)];
            Dictionary<string, object?> before = PublicProperties(cluster);

            object? result = ending.Invoke(cluster, arguments);

            Assert.Equal(false, result);
            Assert.Equal(before, PublicProperties(cluster));
        }
    }

    // Each function move run for real on a function waiting in that move's status, so the false comes from the id alone.
    [Fact]
    public void EveryFunctionMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (string move in FunctionReportMoves)
        {
            Function function = FunctionWaitingFor(move);
            MethodInfo ending = typeof(Function).GetMethod(move, BindingFlags.Public | BindingFlags.Instance)!;
            object?[] arguments = [Guid.NewGuid(), .. ending.GetParameters().Skip(1).Select(ForeignArgument)];
            Dictionary<string, object?> before = PublicProperties(function);

            object? result = ending.Invoke(function, arguments);

            Assert.Equal(false, result);
            Assert.Equal(before, PublicProperties(function));
        }
    }

    private static Function FunctionWaitingFor(string move)
    {
        Function function = TestFunctions.AFunction();
        if (move.StartsWith("Suspension", StringComparison.Ordinal))
        {
            function.Running();
            function.Suspend();
            return function;
        }
        if (move.StartsWith("Deploy", StringComparison.Ordinal))
        {
            function.Deploy(function.WithVersion().Id);
            return function;
        }
        function.Running();
        function.Delete();
        return function;
    }

    // Each load balancer move run for real on a load balancer waiting in that move's status, so the false comes from the id
    // alone: a report naming another operation returns false and leaves every public property as it was.
    [Fact]
    public void EveryLoadBalancerMove_WithAForeignId_ReturnsFalse_AndChangesNoPublicProperty()
    {
        foreach (string move in LoadBalancerReportMoves)
        {
            LoadBalancer loadBalancer = LoadBalancerWaitingFor(move);
            MethodInfo ending = typeof(LoadBalancer).GetMethod(move, BindingFlags.Public | BindingFlags.Instance)!;
            object?[] arguments = [Guid.NewGuid(), .. ending.GetParameters().Skip(1).Select(ForeignArgument)];
            Dictionary<string, object?> before = PublicProperties(loadBalancer);

            object? result = ending.Invoke(loadBalancer, arguments);

            Assert.Equal(false, result);
            Assert.Equal(before, PublicProperties(loadBalancer));
        }
    }

    private static LoadBalancer LoadBalancerWaitingFor(string move)
    {
        const string subnet = "2001:db8:0:9::/64";
        Guid tenantId = TestTenant.WithRoomToSpare().Id;
        Guid networkId = Guid.NewGuid();
        Vm backend = Vm.Create(tenantId, networkId, "shape", "m", "tpl", "cluster-a", 20);
        backend.CreateSucceeded(backend.Operation.PendingId!.Value, "vm-shape", VmStatus.Running, "10.0.0.9", null);
        LoadBalancer lb = LoadBalancer.Create(tenantId, "shape", networkId, "net-shape", subnet, "cluster-a",
            LoadBalancerVip.For(subnet, 1), [new LoadBalancerListenerSpec(LoadBalancerProtocol.TCP, 80, 8080)], [backend]);
        if (move.StartsWith("Create", StringComparison.Ordinal))
        {
            return lb;
        }
        lb.CreateSucceeded(lb.Operation.PendingId!.Value, lb.Vip);
        if (move.StartsWith("Update", StringComparison.Ordinal))
        {
            lb.Update([new LoadBalancerListenerSpec(LoadBalancerProtocol.UDP, 53, 53)], [backend]);
        }
        else
        {
            lb.Delete();
        }
        return lb;
    }

    private static Volume VolumeWaitingFor(string move)
    {
        Volume volume = Volume.Create(TestTenant.WithRoomToSpare().Id, "shape", "cluster-a", "std", 10);
        if (move.StartsWith("Create", StringComparison.Ordinal))
        {
            return volume;
        }
        volume.MarkCreated("vol-shape");
        if (move.StartsWith("Delete", StringComparison.Ordinal))
        {
            volume.Delete();
            return volume;
        }
        Vm vm = Vm.Create(TestTenant.WithRoomToSpare().Id, Guid.NewGuid(), "shape", "m", "tpl", "cluster-a", 20);
        vm.CreateSucceeded(vm.Operation.PendingId!.Value, "vm-shape", VmStatus.Running, "10.0.0.9", null);
        volume.Attach(vm);
        if (move.StartsWith("Detach", StringComparison.Ordinal))
        {
            volume.MarkAttached(vm.Id);
            volume.Detach();
        }
        return volume;
    }

    private static VolumeSnapshot VolumeSnapshotWaitingFor(string move)
    {
        Volume volume = Volume.Create(TestTenant.WithRoomToSpare().Id, "shape", "cluster-a", "std", 10);
        volume.MarkCreated("vol-shape");
        VolumeSnapshot snapshot = volume.WithSnapshot("shape");
        if (move.StartsWith("Create", StringComparison.Ordinal))
        {
            return snapshot;
        }
        snapshot.MarkCreated("vol-shape/s1");
        volume.DeleteSnapshot(snapshot.Id);
        return snapshot;
    }

    // A volume or snapshot report after the operation id: a plausible value for each other parameter of the move.
    private static object? StorageForeignArgument(ParameterInfo parameter)
    {
        if (parameter.ParameterType == typeof(bool)) return true;
        if (parameter.ParameterType == typeof(Guid?)) return Guid.NewGuid();
        if (parameter.Name == "externalId") return "foreign";
        return "late";
    }

    private static object? ForeignArgument(ParameterInfo parameter)
    {
        if (parameter.ParameterType == typeof(NetworkStatus?)) return NetworkStatus.Created;
        if (parameter.ParameterType == typeof(FirewallRuleStatus?)) return FirewallRuleStatus.enabled;
        if (parameter.ParameterType == typeof(FunctionHostnameStatus?)) return FunctionHostnameStatus.Active;
        if (parameter.Name == "externalId") return "foreign";
        return "late";
    }

    private static Vm VmWaitingFor(string move)
    {
        Vm vm = Vm.Create(TestTenant.WithRoomToSpare().Id, Guid.NewGuid(), "shape", "m", "tpl", "cluster-a", 20);
        if (move.StartsWith("Create", StringComparison.Ordinal))
        {
            return vm;
        }
        bool fromStopped = move.StartsWith("Start", StringComparison.Ordinal);
        vm.CreateSucceeded(vm.Operation.PendingId!.Value, "vm-shape", fromStopped ? VmStatus.Stopped : VmStatus.Running, null, null);
        if (move.StartsWith("Start", StringComparison.Ordinal)) vm.Start(Guid.NewGuid());
        else if (move.StartsWith("Stop", StringComparison.Ordinal)) vm.Stop(Guid.NewGuid());
        else vm.Delete(Guid.NewGuid());
        return vm;
    }

    // The operation id first, then a plausible value for every other parameter of the move.
    private static object?[] VmReportArguments(MethodInfo move, Guid operationId)
    {
        var arguments = new List<object?> { operationId };
        foreach (ParameterInfo parameter in move.GetParameters().Skip(1))
        {
            if (parameter.ParameterType == typeof(VmStatus?)) arguments.Add(VmStatus.Running);
            else if (parameter.Name == "externalId") arguments.Add("foreign");
            else arguments.Add("late");
        }
        return [.. arguments];
    }

    private static Dictionary<string, object?> PublicProperties(object aggregate) =>
        aggregate.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && !typeof(System.Collections.IEnumerable).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(string))
            .ToDictionary(p => p.Name, p => p.GetValue(aggregate));

    // ---------- source text: handlers lock, payloads carry the id ----------

    // A VM snapshot is reached through its VM, so every snapshot handler locks the VM's row: the create for the cap,
    // the rest so two requests on one snapshot take turns. A metric batch writes its own table and no VM's status
    // (titan-ops features/vm/design.md#vm-metrics), so it locks nothing; neither does an SSH or console session, which
    // records who opened it and changes nothing on the VM (titan-ops features/vm/design.md#vm-console); nor does the update:
    // name and stop timeout are Titan-side, and a stop racing it records the value it read under its own lock, so the change
    // reaches the next stop (titan-ops features/vm/design.md#vm-stop-timeout).
    [Fact]
    public void EveryVmLifecycleHandler_LocksTheRow()
    {
        AssertEveryHandlerLocks(
            [Path.Combine("Titan.Application", "Commands", "Compute", "Vm"), Path.Combine("Titan.Application", "Commands", "Admin", "Vm"),
                Path.Combine("Titan.Application", "Commands", "Compute", "VmSnapshot"),
                Path.Combine("Titan.Application", "Commands", "Compute", "VmKeyAddition")],
            except: ["UpdateVm", "RequestVmSsh", "RequestVmConsole", "RecordVmMetrics"], atLeast: 14, "VM");
    }

    // A volume's create makes a new row, so it has nothing to lock; a snapshot's create locks its volume for the cap.
    [Fact]
    public void EveryVolumeLifecycleHandler_LocksTheRow()
    {
        AssertEveryHandlerLocks(
            [Path.Combine("Titan.Application", "Commands", "Compute", "Volume"), Path.Combine("Titan.Application", "Commands", "Compute", "VolumeSnapshot")],
            except: ["CreateVolumeCommandHandler"], atLeast: 10, "volume");
    }

    // A network's create makes a new row, so it has nothing to lock; a rule's create locks its network for the cap.
    [Fact]
    public void EveryNetworkLifecycleHandler_LocksTheRow()
    {
        AssertEveryHandlerLocks(
            [Path.Combine("Titan.Application", "Commands", "Networking", "Network"), Path.Combine("Titan.Application", "Commands", "Networking", "FirewallRule")],
            except: ["CreateNetworkCommandHandler", "RenameNetworkCommandHandler"], atLeast: 7, "network");
    }

    // A load balancer's create makes a new row, so it has nothing to lock (it locks its network); a rename is Titan-side
    // metadata only (titan-ops features/load-balancer/design.md#lb-rename).
    [Fact]
    public void EveryLoadBalancerLifecycleHandler_LocksTheRow()
    {
        AssertEveryHandlerLocks(
            [Path.Combine("Titan.Application", "Commands", "Compute", "LoadBalancer")],
            except: ["CreateLoadBalancerCommandHandler", "RenameLoadBalancerCommandHandler"], atLeast: 4, "load balancer");
    }

    // Every template handler is a request or a report on rows that already exist: sync-all locks each template it asks
    // a sync of, the two callbacks lock the template they report on.
    [Fact]
    public void EveryTemplateLifecycleHandler_LocksTheRow()
    {
        AssertEveryHandlerLocks([Path.Combine("Titan.Application", "Commands", "Catalog", "VmTemplate")],
            except: [], atLeast: 3, "template");
    }

    // As the template's: sync-all locks each runtime it asks a sync of, the two callbacks lock the runtime they report on.
    [Fact]
    public void EveryFunctionRuntimeLifecycleHandler_LocksTheRow()
    {
        AssertEveryHandlerLocks([Path.Combine("Titan.Application", "Commands", "Catalog", "FunctionRuntime")],
            except: [], atLeast: 3, "function runtime");
    }

    // Every function handler but the create, which makes a new row, is an operation or a report on one that exists: it
    // locks the function. The upload locks it for its last step only, after the bucket and the registry.
    [Fact]
    public void EveryFunctionLifecycleHandler_LocksTheRow()
    {
        AssertEveryHandlerLocks([Path.Combine("Titan.Application", "Commands", "Compute", "Function")],
            except: ["CreateFunctionCommandHandler"], atLeast: 6, "function");
    }

    // An admin's restore reads its source to copy it (titan-ops features/backup/design.md#restore-as-new-resource): the
    // VM or volume is locked, so a delete of the source and its restore take turns, and the volumes of a VM are read
    // under their own locks, VM first. The two schedule handlers of the folder make and change no resource.
    [Fact]
    public void EveryRestoreFromBackupHandler_LocksItsSource()
    {
        AssertEveryHandlerLocks([Path.Combine("Titan.Application", "Commands", "Admin", "Backup")],
            except: ["ScheduleBackups", "PruneBackupsOfGoneResources"], atLeast: 2, "restore from backup");
    }

    private static void AssertEveryHandlerLocks(string[] folders, string[] except, int atLeast, string resource)
    {
        var handlers = folders
            .SelectMany(f => Directory.EnumerateFiles(Path.Combine(RepoRoot.ControlPlane, f), "*CommandHandler.cs"))
            .Where(f => !except.Any(e => Path.GetFileName(f).StartsWith(e, StringComparison.Ordinal)))
            .ToList();
        Assert.True(handlers.Count >= atLeast, $"only {handlers.Count} {resource} lifecycle handlers found — the scan is blind");

        var unlocked = handlers
            .Where(f => !File.ReadAllText(f).Contains("ForUpdateAsync(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();
        Assert.True(unlocked.Count == 0,
            $"{resource} lifecycle handlers that read without the row lock (titan-ops architecture/resource-lifecycle.md#one-key-per-request): "
            + string.Join(", ", unlocked));
    }

    [Fact]
    public void EveryVmCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        var vmEnqueues = Regex.Matches(src, @"public Task EnqueueVm(Create|Delete|Stop|Start|Restore)Async\([\s\S]*?,\s*ct\);")
            .Cast<Match>().ToList();
        Assert.Equal(5, vmEnqueues.Count);

        // A property named requestId, not any mention of the word.
        var without = vmEnqueues.Where(m => !Regex.IsMatch(m.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]")).Select(m => "EnqueueVm" + m.Groups[1].Value).ToList();
        Assert.True(without.Count == 0, "VM command payloads without requestId (titan-ops architecture/resource-lifecycle.md#callback-routes): " + string.Join(", ", without));
    }

    [Fact]
    public void EveryVmKeyAdditionCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        Match enqueue = Regex.Match(src, @"public Task EnqueueVmKeyAdditionCreateAsync\([\s\S]*?,\s*ct\);");
        Assert.True(enqueue.Success, "EnqueueVmKeyAdditionCreateAsync not found: the scan is blind");

        Assert.True(Regex.IsMatch(enqueue.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]"),
            "The key addition command payload carries no requestId (titan-ops architecture/resource-lifecycle.md#callback-routes)");
    }

    [Fact]
    public void EveryVolumeCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        var enqueues = Regex.Matches(src, @"public Task EnqueueVolume(Create|Attach|Detach|Delete|SnapshotCreate|SnapshotDelete|SnapshotRestore|Restore)Async\([\s\S]*?,\s*ct\);")
            .Cast<Match>().ToList();
        Assert.Equal(8, enqueues.Count);

        var without = enqueues.Where(m => !Regex.IsMatch(m.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]")).Select(m => "EnqueueVolume" + m.Groups[1].Value).ToList();
        Assert.True(without.Count == 0, "Volume command payloads without requestId (titan-ops architecture/resource-lifecycle.md#callback-routes): " + string.Join(", ", without));
    }

    [Fact]
    public void EveryVmSnapshotCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        var enqueues = Regex.Matches(src, @"public Task EnqueueVmSnapshot(Create|Revert|Delete)Async\([\s\S]*?,\s*ct\);")
            .Cast<Match>().ToList();
        Assert.Equal(3, enqueues.Count);

        var without = enqueues.Where(m => !Regex.IsMatch(m.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]")).Select(m => "EnqueueVmSnapshot" + m.Groups[1].Value).ToList();
        Assert.True(without.Count == 0, "VM snapshot command payloads without requestId (titan-ops architecture/resource-lifecycle.md#callback-routes): " + string.Join(", ", without));
    }

    // The create and the update build their payload in LoadBalancerPayload, so the scan follows each enqueue into it: an
    // inline payload must name requestId, a helper call must pass it, and the helper must write it.
    [Fact]
    public void EveryLoadBalancerCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        var enqueues = Regex.Matches(src, @"public Task EnqueueLoadBalancer(Create|Update|Delete)Async\([\s\S]*?,\s*ct\);")
            .Cast<Match>().ToList();
        Assert.Equal(3, enqueues.Count);

        Match helper = Regex.Match(src, @"private static object LoadBalancerPayload\((?<params>[^)]*)\)\s*=>\s*new\s*\{(?<body>[\s\S]*?)\};");
        Assert.True(helper.Success, "LoadBalancerPayload not found: the scan cannot follow the create and the update into it");
        int requestIdPosition = helper.Groups["params"].Value.Split(',').Select(p => p.Trim().Split(' ').Last()).ToList().IndexOf("requestId");
        Assert.True(requestIdPosition >= 0, "LoadBalancerPayload takes no requestId");
        bool helperWritesIt = Regex.IsMatch(helper.Groups["body"].Value, @"(^|[\s,{])requestId\s*,");

        var without = new List<string>();
        foreach (Match m in enqueues)
        {
            bool inline = Regex.IsMatch(m.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]");
            Match call = Regex.Match(m.Value, @"LoadBalancerPayload\((?<args>[^;]*?)\),\s*ct\)");
            bool throughTheHelper = call.Success && helperWritesIt
                                    && call.Groups["args"].Value.Split(',').Select(a => a.Trim()).ElementAtOrDefault(requestIdPosition) == "requestId";
            if (!inline && !throughTheHelper) without.Add("EnqueueLoadBalancer" + m.Groups[1].Value);
        }
        Assert.True(without.Count == 0, "Load balancer command payloads without requestId (titan-ops architecture/resource-lifecycle.md#callback-routes): " + string.Join(", ", without));
    }

    [Fact]
    public void EveryTemplateCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        Match enqueue = Regex.Match(src, @"public Task EnqueueTemplateSyncAsync\([\s\S]*?,\s*ct\);");
        Assert.True(enqueue.Success, "EnqueueTemplateSyncAsync not found: the scan is blind");

        Assert.True(Regex.IsMatch(enqueue.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]"),
            "The template sync payload carries no requestId (titan-ops architecture/resource-lifecycle.md#callback-routes)");
    }

    [Fact]
    public void EveryFunctionCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        foreach (string method in new[] { "EnqueueFunctionDeployAsync", "EnqueueFunctionDeleteAsync" })
        {
            Match enqueue = Regex.Match(src, @"public Task " + method + @"\([\s\S]*?,\s*ct\);");
            Assert.True(enqueue.Success, $"{method} not found: the scan is blind");
            Assert.True(Regex.IsMatch(enqueue.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]"),
                $"The {method} payload carries no requestId (titan-ops architecture/resource-lifecycle.md#callback-routes)");
        }
    }

    [Fact]
    public void EveryFunctionRuntimeCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        Match enqueue = Regex.Match(src, @"public Task EnqueueFunctionRuntimeSyncAsync\([\s\S]*?,\s*ct\);");
        Assert.True(enqueue.Success, "EnqueueFunctionRuntimeSyncAsync not found: the scan is blind");

        Assert.True(Regex.IsMatch(enqueue.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]"),
            "The function runtime sync payload carries no requestId (titan-ops architecture/resource-lifecycle.md#callback-routes)");
    }

    [Fact]
    public void EveryNetworkCommandPayload_CarriesTheRequestId()
    {
        string src = File.ReadAllText(Path.Combine(RepoRoot.ControlPlane, "Titan.Infrastructure", "ProviderCommands", "ProviderCommandQueue.cs"));
        var enqueues = Regex.Matches(src, @"public Task Enqueue(NetworkCreate|NetworkDelete|FirewallRuleCreate|FirewallRuleDelete)Async\([\s\S]*?,\s*ct\);")
            .Cast<Match>().ToList();
        Assert.Equal(4, enqueues.Count);

        var without = enqueues.Where(m => !Regex.IsMatch(m.Value, @"new\s*\{(?:[^}]*,)?\s*requestId\s*[,}]")).Select(m => "Enqueue" + m.Groups[1].Value).ToList();
        Assert.True(without.Count == 0, "Network and firewall rule command payloads without requestId (titan-ops architecture/resource-lifecycle.md#callback-routes): " + string.Join(", ", without));
    }
}
