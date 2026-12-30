using Titan.Domain.Exceptions;
using Titan.Domain.Model;
using Titan.Domain.Values;

namespace Titan.Domain.Aggregates.Vm;

public partial class Vm : IAggregateRoot
{
    /// A VM's name: 1 to 64 letters, digits or hyphens, starting with a letter or digit (RFC 952 host name). The
    /// validators read these two, so the /v1 spec carries the same pattern (titan-ops features/vm/design.md#vm-name-limit).
    public const int NameMaxLength = 64;
    public const string NamePattern = "^[a-zA-Z0-9][a-zA-Z0-9-]*$";

    /// The disk size that asks for no override: the worker sizes the root disk only above it, so the VM gets
    /// Incus's default, 10 GiB (OpenViCloud/titan-incus-worker:resource/vm/create.go).
    public const int ImageDiskSize = 0;

    /// How long a stop waits for the guest to shut itself down before the worker cuts the power
    /// (titan-ops features/vm/design.md#vm-stop-timeout). The validators read Min and Max, so the /v1 spec carries the range.
    public const int DefaultStopTimeoutSeconds = 120;
    public const int MinStopTimeoutSeconds = 30;
    public const int MaxStopTimeoutSeconds = 1800;

    public Guid Id { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid NetworkId { get; private set; }
    public string Name { get; private set; } = default!;
    /// The one status the API shows (titan-ops features/vm/design.md#vm-status). Only an operation, a report ending it, or
    /// an observation at rest writes it, each through the moves of Vm.Creation.cs, Vm.Start.cs, Vm.Stop.cs, Vm.Snapshots.cs,
    /// Vm.Deletion.cs and Vm.Observation.cs.
    public VmStatus Status { get; private set; }
    /// The operation waiting on its command's report, the last one that failed, and the Incus status seen while one waits
    /// (titan-ops features/vm/design.md#vm-status). The aggregate only compares a report's id with the pending one; the
    /// status says what the operation asks for (titan-ops architecture/resource-lifecycle.md#invariants). A snapshot create
    /// or revert holds no id here: the snapshot holds it, and the VM is Snapshotting.
    public VmOperation Operation { get; private set; } = VmOperation.None;

    /// The Incus status the VM holds as far as Titan last knew, null when none is known (titan-ops
    /// architecture/desired-and-current.md#provider-state-is-verbatim): the status seen while an operation waits, else
    /// Status when it is one of the five Incus statuses (IsIncusStatus). Worked out, never stored, and not on /v1:
    /// billing reads it, a lapse returns to it, and the reconciler compares the instance with it.
    public VmStatus? InstanceStatus
    {
        get
        {
            if (Operation.LastSeenStatus != null)
            {
                return Operation.LastSeenStatus;
            }
            if (IsIncusStatus(Status))
            {
                return Status;
            }
            return null;
        }
    }
    public string? ExternalId { get; private set; }
    public string? IpAddress { get; private set; }
    public string? PublicIpv6Address { get; private set; }
    public string VmOfferingId { get; private set; } = default!;
    public string TemplateId { get; private set; } = default!;
    public string ClusterId { get; private set; } = default!;
    public int DiskSizeGb { get; private set; }
    /// The value a stop records in its command: changing it later does not reach a stop already asked.
    public int StopTimeoutSeconds { get; private set; }
    public string? UserData { get; private set; }
    /// An admin restored this VM from a backup archive of another VM of the tenant
    /// (titan-ops features/backup/design.md#restore-as-new-resource). The tenant's own VM in every other way; it never
    /// counts toward MaxVms and is never billed. Written once, by RestoreFromBackup.
    public bool RestoredFromBackup { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// The VM's snapshots, each an instance snapshot on Incus named under the instance; rows are kept after Deleted
    /// (titan-ops features/vm/design.md#vm-snapshot). The repository loads them with the VM.
    private readonly List<VmSnapshot> _snapshots = [];
    public IReadOnlyCollection<VmSnapshot> Snapshots => _snapshots;

    /// What counts toward MaxVmSnapshotsPerVm (titan-ops features/vm/design.md#vm-snapshot-counting).
    public int SnapshotQuotaUsage => _snapshots.Count(s => s.CountsTowardQuota);

    /// Counts toward MaxVms (titan-ops features/vm/design.md#counting-and-billing): the instance exists or its create
    /// waits. A create that failed before Incus had the instance, an instance not found, and a VM whose delete was asked
    /// do not count; nor does a VM restored from a backup, in any status
    /// (titan-ops features/backup/design.md#restore-as-new-resource). VmRepository.CountActiveByTenantAsync writes the
    /// same test in SQL (titan-ops architecture/domain-methods.md#plain-code).
    public bool OccupiesQuota =>
        !RestoredFromBackup
        && Status != VmStatus.Deleting
        && Status != VmStatus.Deleted
        && Status != VmStatus.NotFound
        && Status != VmStatus.Failed;

    /// Billed while the instance holds CPU and RAM (titan-ops features/vm/design.md#counting-and-billing): every Incus
    /// status but Stopped keeps the qemu process alive (incus driver_qemu.go statusCode). A stop or delete in flight
    /// still bills while Incus last said so. Not found and Deleted need no test of their own: neither holds an Incus
    /// status, and a Deleted VM ignores every later observation. A VM restored from a backup is never billed
    /// (titan-ops features/backup/design.md#restore-as-new-resource). VmRepository.ListBillableAsync writes the same
    /// test in SQL.
    public bool IsBilled =>
        !RestoredFromBackup
        && (InstanceStatus == VmStatus.Running
            || InstanceStatus == VmStatus.Ready
            || InstanceStatus == VmStatus.Frozen
            || InstanceStatus == VmStatus.Error);

    /// Holds its network while the instance may be on Incus, a delete in flight included (Incus refuses to delete a
    /// network an instance still uses), or while its create waits (titan-ops features/vm/design.md#counting-and-billing).
    /// NetworkRepository.HasActiveVmsAsync writes the same test in SQL.
    public bool HasNetwork =>
        Status != VmStatus.Deleted
        && Status != VmStatus.NotFound
        && Status != VmStatus.Failed;

    /// Deleted absorbs every later report and observation (titan-ops architecture/resource-lifecycle.md#invariants):
    /// a late poll that revived a deleted VM would bill a machine that no longer exists. The repository's list, name and
    /// reconciler queries write !IsDeleted in SQL (titan-ops architecture/domain-methods.md#plain-code).
    public bool IsDeleted => Status == VmStatus.Deleted;

    /// Incus holds the instance as far as Titan last knew: it has a provider id, was not reported missing, and its
    /// delete has not ended. A backup has something to export only then.
    public bool HasAnInstance =>
        ExternalId != null
        && Status != VmStatus.NotFound
        && Status != VmStatus.Deleted;

    /// The five statuses that are Incus statuses for a QEMU instance (incus driver_qemu.go statusCode): the only ones a
    /// worker reports, and the only ones InstanceStatus can be.
    public static bool IsIncusStatus(VmStatus status) =>
        status == VmStatus.Running
        || status == VmStatus.Ready
        || status == VmStatus.Stopped
        || status == VmStatus.Frozen
        || status == VmStatus.Error;

    /// A worker reports only the five Incus statuses; any other status in a report is the worker's bug. No status at all
    /// (null) is a report that read none, not a foreign one.
    private static bool IsForeignStatus(VmStatus? status) => status != null && !IsIncusStatus(status.Value);

    /// An operation waits on its command: only the report carrying its id moves the status on. A snapshot create or
    /// revert waits on its own command, whose id the snapshot holds (titan-ops features/vm/design.md#vm-snapshot).
    private bool IsTransitionStatus =>
        Status == VmStatus.Creating
        || Status == VmStatus.Starting
        || Status == VmStatus.Stopping
        || Status == VmStatus.Deleting
        || Status == VmStatus.Snapshotting;

    private Vm() { }

    // ---- Intent (titan-ops architecture/intent-and-observation.md#intent-versus-observation): an operation from a person, refused when illegal.
    // What an operation may do in each Incus status is what Incus itself allows there
    // (titan-ops features/vm/design.md#operations-follow-incus). An intent only checks the move and writes the status,
    // under the operation id the handler chose; an accepted Stop, Start, Delete toward the provider or snapshot hands
    // the instance name back to the handler (titan-ops architecture/intent-and-observation.md#aggregate-hands-out-provider-id).
    // A repeat or an already-done operation is refused; the handler recognises it before calling
    // (titan-ops architecture/intent-and-observation.md#domain-refuses-a-repeat).

    /// An intent that changes the instance's status waits while an operation is running: only that operation's own
    /// report, or an observation at rest, moves the status on.
    private void EnsureNotInTransition()
    {
        if (IsTransitionStatus)
        {
            throw new BusinessException("VM_INVALID_STATUS", "Another operation for this VM is still in progress.");
        }
    }

    /// Only a VM the provider holds has a command to wait on, or an instance to name.
    private void EnsureOnTheProvider()
    {
        if (ExternalId == null)
        {
            throw new BusinessException("VM_INVALID_STATUS", "VM has no provider resource yet.");
        }
    }

    /// The instance name, handed out only once one came back from Incus
    /// (titan-ops architecture/intent-and-observation.md#aggregate-hands-out-provider-id): for another aggregate that has
    /// checked this VM through one of its Ensure* guards, or a caller that listed VMs with an instance.
    public string GetExternalId()
    {
        EnsureOnTheProvider();
        return ExternalId!;
    }

    /// Intent, Titan-side display name only. The aggregate carries it out itself, so the check sits inside
    /// the mutation (titan-ops architecture/intent-and-observation.md#validate-inside-the-mutation).
    public void Rename(string newName)
    {
        if (IsDeleted)
            throw new BusinessException("VM_INVALID_STATUS", "VM cannot be renamed in its current state.");
        Name = newName;
    }

    /// Intent, Titan-side only, as Rename: the worker reads the value from the next stop's command.
    public void ChangeStopTimeout(int seconds)
    {
        if (IsDeleted)
            throw new BusinessException("VM_INVALID_STATUS", "The stop timeout of a deleted VM cannot be changed.");
        StopTimeoutSeconds = seconds;
    }

    private static readonly System.Text.RegularExpressions.Regex NameShape = new(NamePattern, System.Text.RegularExpressions.RegexOptions.Compiled);

    /// The shape rule of a VM name. The command handlers ask it before they build or rename a VM
    /// (titan-ops architecture/domain-methods.md#names-and-sizes); the aggregate takes the name it is given.
    public static bool IsAName(string? name) =>
        name != null && name.Length > 0 && name.Length <= NameMaxLength && NameShape.IsMatch(name);

    /// The shape rule of the name of one of this VM's snapshots: 1 to 100 characters, not blank.
    public static bool IsASnapshotName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= VmSnapshot.NameMaxLength;

    /// The image's own size (0) or a positive number of GB.
    public static bool IsADiskSize(int diskSizeGb) => diskSizeGb >= ImageDiskSize;

    /// The rule of a stop timeout; the command handlers ask it before they build a VM or change the value.
    public static bool IsAStopTimeout(int seconds) => seconds >= MinStopTimeoutSeconds && seconds <= MaxStopTimeoutSeconds;

    // The report of an operation's own command (titan-ops architecture/resource-lifecycle.md#shape) is the one thing that
    // ends an operation. One method per move, in the partial file of its operation (CreateSucceeded and CreateFailed in
    // Vm.Creation.cs, and so on): each checks the VM waits in that move's status under the reported id, and returns
    // false, changing nothing, for any other report (a Done that arrived twice, the report of another operation, a VM
    // already Deleted). The handler picks the method by the status and the outcome.
}
