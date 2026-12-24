using Titan.Domain.Exceptions;

namespace Titan.Domain.Aggregates.Function;

public partial class FunctionHostname
{
    /// The function's delete Done removed the hostname with it, whatever it held. A hostname already Deleted stays.
    internal void EndWithItsFunction()
    {
        if (IsDeleted)
        {
            return;
        }
        Status = FunctionHostnameStatus.Deleted;
        Operation = Operation.ReturnedToRest();
    }

    /// Intent: remove the hostname from Cloudflare and the cluster. Always through the worker, even a Failed add: the add
    /// may have made a part before it gave up, and the delete skips what is not there. Refuses an add still waiting, a
    /// repeat and a hostname already deleted; the handler answers a repeat first
    /// (titan-ops architecture/intent-and-observation.md#domain-refuses-a-repeat).
    internal Guid Delete()
    {
        if (Status == FunctionHostnameStatus.Creating)
        {
            throw new BusinessException("INVALID_STATUS", "The hostname is still being added. Wait for it before deleting.");
        }
        if (IsDeletedOrDeleting)
        {
            throw new BusinessException("INVALID_STATUS", $"A hostname that is {Status} cannot be deleted again.");
        }
        Guid operationId = Guid.NewGuid();
        FunctionHostnameStatus? seen = InstanceStatus;
        Status = FunctionHostnameStatus.Deleting;
        Operation = Operation.Asked(operationId, DateTimeOffset.UtcNow, seen);
        return operationId;
    }

    /// The delete command ended Done: the hostname is gone and its name free. Ignored, returning false, when it names
    /// another operation than the delete the hostname waits on.
    internal bool DeleteSucceeded(Guid operationId)
    {
        if (!IsWaitingOn(operationId, FunctionHostnameStatus.Deleting))
        {
            return false;
        }
        Status = FunctionHostnameStatus.Deleted;
        Operation = Operation.Done();
        return true;
    }

    /// The delete command gave up: the hostname rests again in the state the report carries, else the worker state Titan
    /// last knew (InstanceStatus), else Unknown, with the reason. Ignored, returning false, when it names another operation than the delete it waits on.
    internal bool DeleteFailed(Guid operationId, FunctionHostnameStatus? status, string? reason, string? detail)
    {
        if (!IsWaitingOn(operationId, FunctionHostnameStatus.Deleting))
        {
            return false;
        }
        EnsureAWorkerStatus(status);
        FunctionHostnameStatus resting = status ?? InstanceStatus ?? FunctionHostnameStatus.Unknown;
        Operation = Operation.Failed(reason, detail, DateTimeOffset.UtcNow);
        Status = resting;
        NoteWhenActive();
        return true;
    }
}
