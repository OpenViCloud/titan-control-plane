using System.Text.Json;
using Titan.Application.Abstractions;
using Titan.Domain.Aggregates.LoadBalancer;
using Titan.Domain.Aggregates.Network;
using Titan.Domain.Aggregates.ProviderCommand;
using Titan.Domain.Aggregates.Vm;
using Titan.Domain.Aggregates.Volume;
using NetworkAggregate = Titan.Domain.Aggregates.Network.Network;
using VmAggregate = Titan.Domain.Aggregates.Vm.Vm;
using VmOfferingAggregate = Titan.Domain.Aggregates.VmOffering.VmOffering;
using VmTemplateAggregate = Titan.Domain.Aggregates.VmTemplate.VmTemplate;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;
using FunctionRuntimeAggregate = Titan.Domain.Aggregates.FunctionRuntime.FunctionRuntime;
using FunctionKey = Titan.Domain.Aggregates.Function.FunctionKey;
using FunctionVersion = Titan.Domain.Aggregates.Function.FunctionVersion;
using FunctionHostname = Titan.Domain.Aggregates.Function.FunctionHostname;
using VolumeAggregate = Titan.Domain.Aggregates.Volume.Volume;
using Titan.Domain.Repositories;

namespace Titan.Infrastructure.ProviderCommands;

/// Stages provider commands in the scope's DbContext (titan-ops architecture/provider-and-worker.md#provider-command-table).
/// Keys are the former workflow ids, so the repeat rules of titan-ops architecture/intent-and-observation.md#intent-has-identity
/// keep their shape, except those of the resources on the request lifecycle, which carry the request id
/// (titan-ops architecture/resource-lifecycle.md#one-key-per-request); payload property names are what the worker reads,
/// and only those: the cluster goes on the row, which the worker reads from the lease.
public class ProviderCommandQueue(IProviderCommandRepository repository, TimeProvider clock) : IProviderCommandQueue
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Network and firewall rule: one row per request, as the VM's (titan-ops architecture/resource-lifecycle.md#one-key-per-request).
    public Task EnqueueNetworkCreateAsync(NetworkAggregate network, Guid requestId, string projectName,
        string? publicIpv6RouterAddress, CancellationToken ct = default) =>
        EnqueueAsync(NetworkCreateKey(network.Id, requestId), ProviderCommandKinds.NetworkCreate, network.ClusterId, network.TenantId, resourceId: null,
            new
            {
                networkId = network.Id, requestId, name = network.Name.Value, projectName,
                cidr = network.ChosenCidr?.Value ?? "", defaultIngressPolicy = network.DefaultIngressPolicy.ToString(),
                defaultEgressPolicy = network.DefaultEgressPolicy.ToString(), publicIpv6Subnet = network.PublicIpv6Subnet ?? "",
                publicIpv6RouterAddress = publicIpv6RouterAddress ?? ""
            }, ct);

    public Task EnqueueNetworkDeleteAsync(NetworkAggregate network, Guid requestId, string externalNetworkId,
        string projectName, CancellationToken ct = default) =>
        EnqueueAsync(NetworkDeleteKey(network.Id, requestId), ProviderCommandKinds.NetworkDelete, network.ClusterId, network.TenantId, resourceId: null,
            new { networkId = network.Id, requestId, externalNetworkId, projectName }, ct);

    // The worker builds the ACL entry from these (OpenViCloud/titan-incus-worker:resource/firewall/rule.go AclRule), with
    // direction and protocol in its lower-case spelling, and names the ACL from networkId (resource/firewall/create.go).
    public Task EnqueueFirewallRuleCreateAsync(NetworkAggregate network, FirewallRule rule, Guid requestId,
        string projectName, CancellationToken ct = default) =>
        EnqueueAsync(FirewallRuleCreateKey(rule.Id, requestId), ProviderCommandKinds.FirewallRuleCreate, network.ClusterId, network.TenantId, resourceId: null,
            new
            {
                ruleId = rule.Id, requestId, networkId = network.Id, direction = rule.Direction.ToString().ToLowerInvariant(),
                protocol = rule.Protocol.ToString().ToLowerInvariant(), startPort = rule.StartPort, endPort = rule.EndPort,
                cidr = rule.Cidr.Value, projectName
            }, ct);

    // networkId: the worker needs it for the callback URL that reports the delete (titan-ops architecture/desired-and-current.md#forget-on-provider-confirm).
    public Task EnqueueFirewallRuleDeleteAsync(NetworkAggregate network, FirewallRule rule, Guid requestId,
        string externalRuleId, string projectName, CancellationToken ct = default) =>
        EnqueueAsync(FirewallRuleDeleteKey(rule.Id, requestId), ProviderCommandKinds.FirewallRuleDelete, network.ClusterId, network.TenantId, resourceId: null,
            new { ruleId = rule.Id, requestId, networkId = network.Id, externalRuleId, projectName }, ct);

    // `network-{kind}-{networkId}-{requestId}` and `firewall-rule-{kind}-{ruleId}-{requestId}`: the stuck-request query
    // rebuilds the key from the waiting request (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
    internal static string NetworkCreateKey(Guid networkId, Guid requestId) => $"network-create-{networkId}-{requestId}";
    internal static string NetworkDeleteKey(Guid networkId, Guid requestId) => $"network-delete-{networkId}-{requestId}";
    internal static string FirewallRuleCreateKey(Guid ruleId, Guid requestId) => $"firewall-rule-create-{ruleId}-{requestId}";
    internal static string FirewallRuleDeleteKey(Guid ruleId, Guid requestId) => $"firewall-rule-delete-{ruleId}-{requestId}";

    // VM: one row per request, the key carries the request id, so no key is ever reused
    // (titan-ops architecture/resource-lifecycle.md#one-key-per-request). The payload carries requestId for the
    // worker's report.
    public Task EnqueueVmCreateAsync(VmAggregate vm, Guid requestId, VmOfferingAggregate offering, string externalTemplateId,
        string externalNetworkId, string projectName, string? vendorData, CancellationToken ct = default) =>
        EnqueueAsync(VmCreateKey(vm.Id, requestId), ProviderCommandKinds.VmCreate, vm.ClusterId, vm.TenantId, vm.Id,
            new
            {
                vmId = vm.Id, requestId, name = vm.Name, vcpuCount = offering.VcpuCount,
                memoryMb = offering.MemoryMb, templateId = externalTemplateId, externalNetworkId,
                projectName, diskSizeGb = vm.DiskSizeGb, userData = vm.UserData ?? "", vendorData = vendorData ?? ""
            }, ct);

    public Task EnqueueVmDeleteAsync(VmAggregate vm, Guid requestId, string externalVmId, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(VmDeleteKey(vm.Id, requestId), ProviderCommandKinds.VmDelete, vm.ClusterId, vm.TenantId, vm.Id,
            new { vmId = vm.Id, requestId, externalVmId, projectName }, ct);

    // The worker shuts the guest down and waits stopTimeoutSeconds before it cuts the power; the value is the VM's when the
    // stop is recorded, and the stuck-request query reads it back from this payload
    // (titan-ops features/vm/design.md#vm-stop-timeout).
    public Task EnqueueVmStopAsync(VmAggregate vm, Guid requestId, string externalVmId, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(VmStopKey(vm.Id, requestId), ProviderCommandKinds.VmStop, vm.ClusterId, vm.TenantId, vm.Id,
            new { vmId = vm.Id, requestId, externalVmId, projectName, stopTimeoutSeconds = vm.StopTimeoutSeconds }, ct);

    public Task EnqueueVmStartAsync(VmAggregate vm, Guid requestId, string externalVmId, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(VmStartKey(vm.Id, requestId), ProviderCommandKinds.VmStart, vm.ClusterId, vm.TenantId, vm.Id,
            new { vmId = vm.Id, requestId, externalVmId, projectName }, ct);

    // `vm-{kind}-{vmId}-{requestId}`: the stuck-request query rebuilds the key from the VM's waiting request
    // (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
    internal static string VmCreateKey(Guid vmId, Guid requestId) => $"vm-create-{vmId}-{requestId}";
    internal static string VmDeleteKey(Guid vmId, Guid requestId) => $"vm-delete-{vmId}-{requestId}";
    internal static string VmStopKey(Guid vmId, Guid requestId) => $"vm-stop-{vmId}-{requestId}";
    internal static string VmStartKey(Guid vmId, Guid requestId) => $"vm-start-{vmId}-{requestId}";

    // VM snapshot: one row per request, as the VM's (titan-ops architecture/resource-lifecycle.md#one-key-per-request).
    public Task EnqueueVmSnapshotCreateAsync(VmAggregate vm, VmSnapshot snapshot, Guid requestId, string externalVmId,
        string projectName, CancellationToken ct = default) =>
        EnqueueAsync(VmSnapshotCreateKey(snapshot.Id, requestId), ProviderCommandKinds.VmSnapshotCreate, vm.ClusterId, vm.TenantId, vm.Id,
            new { snapshotId = snapshot.Id, requestId, vmId = vm.Id, externalVmId, projectName }, ct);

    public Task EnqueueVmSnapshotRevertAsync(VmAggregate vm, VmSnapshot snapshot, Guid requestId, string externalSnapshotId,
        string projectName, CancellationToken ct = default) =>
        EnqueueAsync(VmSnapshotRevertKey(snapshot.Id, requestId), ProviderCommandKinds.VmSnapshotRevert, vm.ClusterId, vm.TenantId, vm.Id,
            new { snapshotId = snapshot.Id, requestId, vmId = vm.Id, externalSnapshotId, projectName }, ct);

    public Task EnqueueVmSnapshotDeleteAsync(VmAggregate vm, VmSnapshot snapshot, Guid requestId, string externalSnapshotId,
        string projectName, CancellationToken ct = default) =>
        EnqueueAsync(VmSnapshotDeleteKey(snapshot.Id, requestId), ProviderCommandKinds.VmSnapshotDelete, vm.ClusterId, vm.TenantId, vm.Id,
            new { snapshotId = snapshot.Id, requestId, vmId = vm.Id, externalSnapshotId, projectName }, ct);

    // `vm-snapshot-{kind}-{snapshotId}-{requestId}`: the stuck-request query rebuilds the key from the snapshot's waiting
    // request (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
    internal static string VmSnapshotCreateKey(Guid snapshotId, Guid requestId) => $"vm-snapshot-create-{snapshotId}-{requestId}";
    internal static string VmSnapshotRevertKey(Guid snapshotId, Guid requestId) => $"vm-snapshot-revert-{snapshotId}-{requestId}";
    internal static string VmSnapshotDeleteKey(Guid snapshotId, Guid requestId) => $"vm-snapshot-delete-{snapshotId}-{requestId}";

    // Key addition: one row per operation, as the VM's (titan-ops architecture/resource-lifecycle.md#one-key-per-request).
    public Task EnqueueVmKeyAdditionCreateAsync(VmAggregate vm, VmKeyAddition addition, Guid requestId, string externalVmId,
        string projectName, List<string> keyLines, CancellationToken ct = default) =>
        EnqueueAsync(VmKeyAdditionCreateKey(addition.Id, requestId), ProviderCommandKinds.VmKeyAdditionCreate, vm.ClusterId, vm.TenantId, vm.Id,
            new { keyAdditionId = addition.Id, requestId, vmId = vm.Id, externalVmId, projectName, keyLines }, ct);

    // `vm-key-addition-create-{keyAdditionId}-{requestId}`: the stuck-request query rebuilds the key from the
    // addition's waiting operation (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
    internal static string VmKeyAdditionCreateKey(Guid keyAdditionId, Guid requestId) => $"vm-key-addition-create-{keyAdditionId}-{requestId}";

    // Volume and volume snapshot: one row per request, as the VM's (titan-ops architecture/resource-lifecycle.md#one-key-per-request).
    // A restore is the new volume's create, so its row is keyed like one and the stuck-request query finds it.
    public Task EnqueueVolumeCreateAsync(VolumeAggregate volume, Guid requestId, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(VolumeCreateKey(volume.Id, requestId), ProviderCommandKinds.VolumeCreate, volume.ClusterId, volume.TenantId, volume.Id,
            new { volumeId = volume.Id, requestId, name = volume.Name, sizeGb = volume.SizeGb, projectName }, ct);

    public Task EnqueueVolumeAttachAsync(VolumeAggregate volume, Guid requestId, string externalVolumeId, string externalVmId,
        string projectName, CancellationToken ct = default) =>
        EnqueueAsync(VolumeAttachKey(volume.Id, requestId), ProviderCommandKinds.VolumeAttach, volume.ClusterId, volume.TenantId, volume.Id,
            new { volumeId = volume.Id, requestId, externalVolumeId, externalVmId, projectName }, ct);

    public Task EnqueueVolumeDetachAsync(VolumeAggregate volume, Guid requestId, string externalVolumeId, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(VolumeDetachKey(volume.Id, requestId), ProviderCommandKinds.VolumeDetach, volume.ClusterId, volume.TenantId, volume.Id,
            new { volumeId = volume.Id, requestId, externalVolumeId, projectName }, ct);

    public Task EnqueueVolumeDeleteAsync(VolumeAggregate volume, Guid requestId, string externalVolumeId, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(VolumeDeleteKey(volume.Id, requestId), ProviderCommandKinds.VolumeDelete, volume.ClusterId, volume.TenantId, volume.Id,
            new { volumeId = volume.Id, requestId, externalVolumeId, projectName }, ct);

    public Task EnqueueVolumeSnapshotCreateAsync(VolumeAggregate volume, VolumeSnapshot snapshot, Guid requestId,
        string externalVolumeId, string projectName, CancellationToken ct = default) =>
        EnqueueAsync(VolumeSnapshotCreateKey(snapshot.Id, requestId), ProviderCommandKinds.VolumeSnapshotCreate, volume.ClusterId, volume.TenantId, volume.Id,
            new { snapshotId = snapshot.Id, requestId, volumeId = volume.Id, externalVolumeId, projectName }, ct);

    public Task EnqueueVolumeSnapshotDeleteAsync(VolumeAggregate volume, VolumeSnapshot snapshot, Guid requestId,
        string externalSnapshotId, string projectName, CancellationToken ct = default) =>
        EnqueueAsync(VolumeSnapshotDeleteKey(snapshot.Id, requestId), ProviderCommandKinds.VolumeSnapshotDelete, volume.ClusterId, volume.TenantId, volume.Id,
            new { snapshotId = snapshot.Id, requestId, volumeId = volume.Id, externalSnapshotId, projectName }, ct);

    // The new volume takes the source's cluster and its own name (titan-ops features/volume/design.md#volume-snapshot).
    // It reads a snapshot of the source volume, so it holds the source, not the new volume
    // (titan-ops features/provider/design.md#tenant-lane).
    public Task EnqueueVolumeSnapshotRestoreAsync(VolumeAggregate sourceVolume, VolumeAggregate newVolume, Guid requestId,
        string externalSnapshotId, string projectName, CancellationToken ct = default) =>
        EnqueueAsync(VolumeCreateKey(newVolume.Id, requestId), ProviderCommandKinds.VolumeSnapshotRestore, newVolume.ClusterId, newVolume.TenantId, sourceVolume.Id,
            new { newVolumeId = newVolume.Id, requestId, externalSnapshotId, name = newVolume.Name, projectName }, ct);

    // `volume-{kind}-{volumeId}-{requestId}` and `volume-snapshot-{kind}-{snapshotId}-{requestId}`: the stuck-request
    // query rebuilds the key from the waiting request (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
    internal static string VolumeCreateKey(Guid volumeId, Guid requestId) => $"volume-create-{volumeId}-{requestId}";
    internal static string VolumeAttachKey(Guid volumeId, Guid requestId) => $"volume-attach-{volumeId}-{requestId}";
    internal static string VolumeDetachKey(Guid volumeId, Guid requestId) => $"volume-detach-{volumeId}-{requestId}";
    internal static string VolumeDeleteKey(Guid volumeId, Guid requestId) => $"volume-delete-{volumeId}-{requestId}";
    internal static string VolumeSnapshotCreateKey(Guid snapshotId, Guid requestId) => $"volume-snapshot-create-{snapshotId}-{requestId}";
    internal static string VolumeSnapshotDeleteKey(Guid snapshotId, Guid requestId) => $"volume-snapshot-delete-{snapshotId}-{requestId}";

    // The schedule asks every hour under the day's key: the day's backup that ran stays done, one that failed runs again.
    public Task EnqueueVmBackupAsync(VmAggregate vm, string externalVmId, string projectName, DateOnly day,
        CancellationToken ct = default) =>
        EnqueueAsync(BackupCommandKeys.Vm(vm.Id, day), ProviderCommandKinds.VmBackup, vm.ClusterId, vm.TenantId, vm.Id,
            new { vmId = vm.Id, externalVmId, projectName, tenantId = vm.TenantId }, ct);

    public Task EnqueueVolumeBackupAsync(VolumeAggregate volume, string externalVolumeId, string projectName, DateOnly day,
        CancellationToken ct = default) =>
        EnqueueAsync(BackupCommandKeys.Volume(volume.Id, day), ProviderCommandKinds.VolumeBackup, volume.ClusterId, volume.TenantId, volume.Id,
            new { volumeId = volume.Id, externalVolumeId, projectName, tenantId = volume.TenantId }, ct);

    // The cluster is on the row, which the worker reads from the lease: the payload carries nothing.
    public Task EnqueueClusterBackupAsync(string clusterId, DateOnly day, CancellationToken ct = default) =>
        EnqueueAsync(BackupCommandKeys.Cluster(clusterId, day), ProviderCommandKinds.ClusterBackup, clusterId, tenantId: null, resourceId: null,
            new { }, ct);

    public Task EnqueueClusterBackupAgainAsync(string clusterId, DateOnly day, int hour, CancellationToken ct = default) =>
        EnqueueAsync(BackupCommandKeys.ClusterAgain(clusterId, day, hour), ProviderCommandKinds.ClusterBackup, clusterId, tenantId: null,
            resourceId: null, new { }, ct);

    // The worker leases it on its drill loop; the tenant is in the payload only, so the row holds no tenant's lane.
    public Task EnqueueRestoreDrillAsync(string clusterId, DateOnly day, string kind, Guid resourceId, string externalId,
        string name, string projectName, Guid tenantId, CancellationToken ct = default) =>
        EnqueueAsync(BackupCommandKeys.RestoreDrill(clusterId, day), ProviderCommandKinds.RestoreDrill, clusterId, tenantId: null,
            resourceId: null, new { kind, resourceId, externalId, name, projectName, tenantId }, ct);

    // An admin's restore of a backup archive (titan-ops features/backup/design.md#restore-as-new-resource) is the new
    // resource's create, so its row is keyed like one and the stuck-request query finds it; the worker reports through
    // the create's route. The worker leases it on the drill's loop, so like the drill's the row carries no tenant: with
    // one it would sit in that tenant's command lane, which another loop leases. It holds the new resource, whose create
    // it is; the source keeps its own commands and backups. From the source's id, tenantId and backupKey the worker
    // rebuilds the archive's object key, so tenantId is written as the backup's payload writes it.
    public Task EnqueueVolumeRestoreAsync(VolumeAggregate sourceVolume, VolumeAggregate newVolume, Guid requestId,
        string backupKey, string projectName, CancellationToken ct = default) =>
        EnqueueAsync(VolumeCreateKey(newVolume.Id, requestId), ProviderCommandKinds.VolumeRestore, sourceVolume.ClusterId, tenantId: null, newVolume.Id,
            new
            {
                newVolumeId = newVolume.Id, requestId, name = newVolume.Name, sourceVolumeId = sourceVolume.Id, backupKey,
                tenantId = sourceVolume.TenantId, projectName, sizeGb = newVolume.SizeGb
            }, ct);

    // volumes: the copies restored with the VM, each by its own volume.restore; its requestId is that copy's create, by
    // which the worker tells a copy whose restore ended from one still being restored. None is an empty list.
    public Task EnqueueVmRestoreAsync(VmAggregate sourceVm, VmAggregate newVm, Guid requestId, string backupKey,
        string projectName, IReadOnlyList<VolumeRestoredWithItsVm> volumes, CancellationToken ct = default) =>
        EnqueueAsync(VmCreateKey(newVm.Id, requestId), ProviderCommandKinds.VmRestore, sourceVm.ClusterId, tenantId: null, newVm.Id,
            new
            {
                vmId = newVm.Id, requestId, name = newVm.Name, sourceVmId = sourceVm.Id, backupKey,
                tenantId = sourceVm.TenantId, projectName, diskSizeGb = newVm.DiskSizeGb, volumes = VolumesRestoredWith(volumes)
            }, ct);

    private static List<object> VolumesRestoredWith(IReadOnlyList<VolumeRestoredWithItsVm> volumes)
    {
        var named = new List<object>();
        foreach (VolumeRestoredWithItsVm volume in volumes)
        {
            named.Add(new { sourceVolumeId = volume.SourceVolumeId, newVolumeId = volume.NewVolumeId, requestId = volume.RequestId });
        }
        return named;
    }

    // Load balancer: one row per request, as the VM's (titan-ops architecture/resource-lifecycle.md#one-key-per-request).
    public Task EnqueueLoadBalancerCreateAsync(LoadBalancer loadBalancer, Guid requestId, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(LoadBalancerCreateKey(loadBalancer.Id, requestId), ProviderCommandKinds.LoadBalancerCreate,
            loadBalancer.ClusterId, loadBalancer.TenantId, resourceId: null, LoadBalancerPayload(loadBalancer, requestId, projectName), ct);

    public Task EnqueueLoadBalancerUpdateAsync(LoadBalancer loadBalancer, Guid requestId, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(LoadBalancerUpdateKey(loadBalancer.Id, requestId), ProviderCommandKinds.LoadBalancerUpdate,
            loadBalancer.ClusterId, loadBalancer.TenantId, resourceId: null, LoadBalancerPayload(loadBalancer, requestId, projectName), ct);

    public Task EnqueueLoadBalancerDeleteAsync(LoadBalancer loadBalancer, Guid requestId, string vip, string projectName,
        CancellationToken ct = default) =>
        EnqueueAsync(LoadBalancerDeleteKey(loadBalancer.Id, requestId), ProviderCommandKinds.LoadBalancerDelete, loadBalancer.ClusterId, loadBalancer.TenantId, resourceId: null,
            new { loadBalancerId = loadBalancer.Id, requestId, externalNetworkId = loadBalancer.ExternalNetworkId, vip, projectName }, ct);

    // `load-balancer-{kind}-{loadBalancerId}-{requestId}`: the stuck-request query rebuilds the key from the load
    // balancer's waiting request (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
    internal static string LoadBalancerCreateKey(Guid loadBalancerId, Guid requestId) => $"load-balancer-create-{loadBalancerId}-{requestId}";
    internal static string LoadBalancerUpdateKey(Guid loadBalancerId, Guid requestId) => $"load-balancer-update-{loadBalancerId}-{requestId}";
    internal static string LoadBalancerDeleteKey(Guid loadBalancerId, Guid requestId) => $"load-balancer-delete-{loadBalancerId}-{requestId}";

    // The asked configuration (titan-ops features/load-balancer/design.md#lb-resource-model); protocol in Incus's spelling.
    private static object LoadBalancerPayload(LoadBalancer lb, Guid requestId, string projectName) =>
        new
        {
            loadBalancerId = lb.Id,
            requestId,
            projectName,
            externalNetworkId = lb.ExternalNetworkId,
            publicIpv6Subnet = lb.NetworkSubnet,
            vip = lb.Vip,
            listeners = lb.DesiredListeners
                .OrderBy(l => l.Protocol).ThenBy(l => l.Port)
                .Select(l => new { protocol = l.Protocol.ToString().ToLowerInvariant(), port = l.Port, targetPort = l.TargetPort })
                .ToList(),
            backends = lb.DesiredBackends
                .OrderBy(b => b.ExternalVmId, StringComparer.Ordinal)
                .Select(b => new { externalVmId = b.ExternalVmId })
                .ToList()
        };

    // One row per sync request of one cluster (titan-ops architecture/resource-lifecycle.md#one-key-per-request).
    public Task EnqueueTemplateSyncAsync(VmTemplateAggregate template, string clusterId, Guid requestId,
        CancellationToken ct = default) =>
        EnqueueAsync(TemplateSyncKey(template.Id, clusterId, requestId), ProviderCommandKinds.TemplateSync, clusterId,
            tenantId: null, resourceId: null,
            new { templateId = template.Id, requestId, name = template.Name, osImageName = template.OsImageName, imageUrl = template.ImageUrl ?? "" }, ct);

    // `template-sync-{templateId}-{clusterId}-{requestId}`: the stuck-request query rebuilds it from the cluster's
    // waiting sync (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
    internal static string TemplateSyncKey(Guid templateId, string clusterId, Guid requestId) =>
        $"template-sync-{templateId}-{clusterId}-{requestId}";

    // As a template's, on the function cluster; no tenant, no resource: the catalog is global
    // (titan-ops features/ovc-function/design.md#runtimes). The worker reads these four
    // (OpenViCloud/titan-function-worker:resource/runtime/sync.go).
    public Task EnqueueFunctionRuntimeSyncAsync(FunctionRuntimeAggregate runtime, string clusterId, Guid requestId,
        CancellationToken ct = default) =>
        EnqueueAsync(FunctionRuntimeSyncKey(runtime.Id, clusterId, requestId), ProviderCommandKinds.FunctionRuntimeSync, clusterId,
            tenantId: null, resourceId: null,
            new { runtimeId = runtime.Id, requestId, name = runtime.Name, image = runtime.Image }, ct);

    // `function-runtime-sync-{runtimeId}-{clusterId}-{requestId}`: the stuck-request query rebuilds it from the cluster's
    // waiting sync, as TemplateSyncKey (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
    internal static string FunctionRuntimeSyncKey(Guid runtimeId, string clusterId, Guid requestId) =>
        $"function-runtime-sync-{runtimeId}-{clusterId}-{requestId}";

    // On the function's own cluster, in its tenant's function lane, held by the function: everything the worker applies
    // comes in the payload, the version's image pinned by digest, its size, and the namespace's quota and limits
    // (titan-ops features/ovc-function/design.md#function-lifecycle). The worker reads these and no other
    // (OpenViCloud/titan-function-worker:resource/function/deploy.go).
    public Task EnqueueFunctionDeployAsync(FunctionAggregate function, FunctionVersion version, Guid requestId,
        CancellationToken ct = default) =>
        EnqueueAsync(FunctionDeployKey(function.Id, requestId), ProviderCommandKinds.FunctionDeploy, function.ClusterId,
            function.TenantId, resourceId: function.Id,
            new
            {
                functionId = function.Id,
                requestId,
                tenantId = function.TenantId,
                versionId = version.Id,
                image = version.Image,
                // Go's bootstrap registers its own handler; the worker reads an empty one as none.
                handler = version.Handler ?? "",
                memoryMiB = version.MemoryMiB,
                cpu = Millicores(version.CpuMillicores),
                timeoutSeconds = version.TimeoutSeconds,
                cronTimeoutSeconds = version.CronTimeoutSeconds,
                minInstances = version.MinInstances,
                maxInstances = version.MaxInstances,
                concurrency = FunctionAggregate.ConcurrencyPerInstance,
                tenantQuota = new
                {
                    memoryMiB = FunctionAggregate.TenantQuotaMemoryMiB,
                    pods = FunctionAggregate.TenantQuotaPods,
                    services = FunctionAggregate.TenantQuotaServices,
                    cronJobs = FunctionAggregate.TenantQuotaCronJobs,
                },
                containerLimits = new
                {
                    defaultMemoryMiB = FunctionAggregate.SidecarMemoryMiB,
                    maxMemoryMiB = FunctionAggregate.MaxMemoryMiB,
                    defaultCpu = Millicores(FunctionAggregate.DefaultCpuMillicores),
                    maxCpu = Millicores(FunctionAggregate.MaxCpuMillicores),
                },
                // The version's configuration (titan-ops features/ovc-function/design.md#function-config): variables
                // verbatim, each secret by id and pinned number, never a value; the worker reads the values itself.
                env = version.Env,
                secrets = version.SecretRefs.Select(r => new { envName = r.EnvName, secretId = r.SecretId, version = r.Version }),
                schedule = version.Schedule ?? "",
                // The URL's key as the cluster is to hold it (titan-ops features/ovc-function/design.md#function-url): its
                // generation, which names the revision, and the SHA-256 of the key, empty when the key is removed. Never the
                // key. null for a function that never had one.
                key = function.KeyForDeploy is FunctionKey key ? new { generation = key.Generation, sha256 = key.Sha256 ?? "" } : null,
            }, ct);

    // The hostnames still on Cloudflare and the cluster go with the function: the worker removes them before the Service.
    public Task EnqueueFunctionDeleteAsync(FunctionAggregate function, Guid requestId, CancellationToken ct = default) =>
        EnqueueAsync(FunctionDeleteKey(function.Id, requestId), ProviderCommandKinds.FunctionDelete, function.ClusterId,
            function.TenantId, resourceId: function.Id,
            new { functionId = function.Id, requestId, tenantId = function.TenantId, hostnames = function.HostnamesForDelete.ToList() }, ct);

    // A hostname's add and remove hold its function (resource_id), so they and the function's deploy or delete take turns.
    // The add names the Knative Service the mapping points at.
    public Task EnqueueFunctionHostnameCreateAsync(FunctionAggregate function, FunctionHostname hostname, Guid requestId,
        CancellationToken ct = default) =>
        EnqueueAsync(FunctionHostnameCreateKey(hostname.Id, requestId), ProviderCommandKinds.FunctionHostnameCreate,
            function.ClusterId, function.TenantId, resourceId: function.Id,
            new
            {
                functionId = function.Id, hostnameId = hostname.Id, requestId, tenantId = function.TenantId,
                hostname = hostname.Hostname.Value, service = function.ExternalId,
            }, ct);

    public Task EnqueueFunctionHostnameDeleteAsync(FunctionAggregate function, FunctionHostname hostname, Guid requestId,
        CancellationToken ct = default) =>
        EnqueueAsync(FunctionHostnameDeleteKey(hostname.Id, requestId), ProviderCommandKinds.FunctionHostnameDelete,
            function.ClusterId, function.TenantId, resourceId: function.Id,
            new
            {
                functionId = function.Id, hostnameId = hostname.Id, requestId, tenantId = function.TenantId,
                hostname = hostname.Hostname.Value,
            }, ct);

    // A suspend when the function's last suspension sent is one, else a resume; the worker reads the ids alone and finds the
    // function's objects by them (OpenViCloud/titan-function-worker:resource/function/suspend.go).
    public Task EnqueueFunctionSuspensionAsync(FunctionAggregate function, Guid requestId, CancellationToken ct = default)
    {
        bool suspend = function.SuspensionSent;
        string key = suspend ? FunctionSuspendKey(function.Id, requestId) : FunctionResumeKey(function.Id, requestId);
        string kind = suspend ? ProviderCommandKinds.FunctionSuspend : ProviderCommandKinds.FunctionResume;
        return EnqueueAsync(key, kind, function.ClusterId, function.TenantId, resourceId: function.Id,
            new { functionId = function.Id, requestId, tenantId = function.TenantId }, ct);
    }

    // `function-{deploy,delete}-{functionId}-{requestId}`: the stuck-request query rebuilds them from the function's waiting
    // request (titan-ops architecture/resource-lifecycle.md#lost-and-stale). A suspend or resume is not in that query: it
    // waits on no status (titan-ops features/ovc-function/design.md#debts).
    internal static string FunctionDeployKey(Guid functionId, Guid requestId) => $"function-deploy-{functionId}-{requestId}";
    internal static string FunctionDeleteKey(Guid functionId, Guid requestId) => $"function-delete-{functionId}-{requestId}";
    internal static string FunctionSuspendKey(Guid functionId, Guid requestId) => $"function-suspend-{functionId}-{requestId}";
    internal static string FunctionResumeKey(Guid functionId, Guid requestId) => $"function-resume-{functionId}-{requestId}";
    // `function-hostname-{create,delete}-{hostnameId}-{requestId}`: the stuck-request query rebuilds them from the hostname's
    // waiting request.
    internal static string FunctionHostnameCreateKey(Guid hostnameId, Guid requestId) => $"function-hostname-create-{hostnameId}-{requestId}";
    internal static string FunctionHostnameDeleteKey(Guid hostnameId, Guid requestId) => $"function-hostname-delete-{hostnameId}-{requestId}";

    // Kubernetes quantity of CPU in millicores.
    private static string Millicores(int millicores) => $"{millicores}m";

    private async Task EnqueueAsync(string key, string kind, string clusterId, Guid? tenantId, Guid? resourceId,
        object payload, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(payload, Json);
        DateTimeOffset now = clock.GetUtcNow();
        ProviderCommand? existing = await repository.FindByKeyAsync(key, ct);
        if (existing == null)
        {
            repository.Add(ProviderCommand.Create(key, kind, clusterId, json, now, tenantId, resourceId));
            return;
        }
        // Absorbed or reopened (ProviderCommand.Reopen); either way the handler's SaveAsync writes the outcome.
        existing.Reopen(json, now);
    }
}
