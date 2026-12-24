using Titan.Domain.Exceptions;
using Titan.Domain.Model;

namespace Titan.Domain.Aggregates.Function;

/// A hostname of the customer's own domain that routes to a function (titan-ops features/ovc-function/design.md#function-custom-domain):
/// a custom hostname on Cloudflare and a domain claim and mapping on the function cluster, each named by the hostname
/// itself, so it has no provider id of its own. A child of Function (titan-ops architecture/code-structure.md#child-entity):
/// the function's delete taking every hostname with it is the function's invariant, so only the root reaches the methods
/// below, through Function.AddHostname, DeleteHostname, Hostname*Succeeded, Hostname*Failed, MarkHostname* and, on the
/// function's delete Done, EndWithItsFunction.
public partial class FunctionHostname : IEntity
{
    public Guid Id { get; private set; }
    public Guid FunctionId { get; private set; }
    public Guid TenantId { get; private set; }
    public CustomHostname Hostname { get; private set; } = default!;
    /// The one status the API shows. Only an operation, a report ending it, an observation at rest, or its function's
    /// delete Done writes it, each through the moves of FunctionHostname.Creation.cs, FunctionHostname.Deletion.cs and
    /// FunctionHostname.Observation.cs.
    public FunctionHostnameStatus Status { get; private set; }
    public FunctionHostnameOperation Operation { get; private set; } = FunctionHostnameOperation.None;
    public DateTimeOffset CreatedAt { get; private set; }
    /// When the hostname was first seen Active; null until then. The expiry job reads it.
    public DateTimeOffset? ActivatedAt { get; private set; }

    private FunctionHostname() { }

    /// The three states the worker reads: the only ones a report or an observation carries.
    public static bool IsWorkerStatus(FunctionHostnameStatus status) =>
        status == FunctionHostnameStatus.WaitingForDns
        || status == FunctionHostnameStatus.WaitingForCertificate
        || status == FunctionHostnameStatus.Active;

    private static void EnsureAWorkerStatus(FunctionHostnameStatus? status)
    {
        if (status != null && !IsWorkerStatus(status.Value))
        {
            throw new BusinessException("INVALID_STATUS", $"'{status}' is not a state a worker reads of a hostname.");
        }
    }

    /// The worker state Titan last knew: the one seen while an operation waits, else Status when it is one. Worked out,
    /// never stored.
    public FunctionHostnameStatus? InstanceStatus
    {
        get
        {
            if (Operation.LastSeenStatus != null)
            {
                return Operation.LastSeenStatus;
            }
            if (IsWorkerStatus(Status))
            {
                return Status;
            }
            return null;
        }
    }

    /// Deleted absorbs every later report and observation (titan-ops architecture/intent-and-observation.md#terminal-state-absorbs).
    public bool IsDeleted => Status == FunctionHostnameStatus.Deleted;

    /// An operation waits on its command: only the report carrying its id moves the status on.
    public bool IsWaiting => Status == FunctionHostnameStatus.Creating || Status == FunctionHostnameStatus.Deleting;

    /// A delete was asked and still waits, or the hostname is gone: a later delete is a repeat, answered like the first
    /// (titan-ops architecture/intent-and-observation.md#domain-refuses-a-repeat).
    public bool IsDeletedOrDeleting => Status == FunctionHostnameStatus.Deleting || IsDeleted;

    /// Counted toward Function.MaxHostnamesPerTenant: every hostname not being removed. A Failed or NotFound one still holds
    /// its name, so it counts until the customer deletes it.
    public bool OccupiesQuota => !IsDeletedOrDeleting;

    /// Never Active, not Deleted, added longer ago than Function.HostnamesExpireUnactivatedAfter, and no operation waits.
    /// FunctionRepository.ListWithExpiredHostnamesAsync writes the same test in SQL.
    public bool IsExpiredAt(DateTimeOffset now) =>
        ActivatedAt == null && !IsWaiting && !IsDeleted && CreatedAt <= now - Function.HostnamesExpireUnactivatedAfter;

    /// The report names the operation the hostname waits on, which its status says.
    private bool IsWaitingOn(Guid operationId, FunctionHostnameStatus waiting) =>
        Status == waiting && Operation.PendingId == operationId;

    /// Remembers the first time the hostname rests Active.
    private void NoteWhenActive()
    {
        if (Status == FunctionHostnameStatus.Active && ActivatedAt == null)
        {
            ActivatedAt = DateTimeOffset.UtcNow;
        }
    }
}
