using Titan.Domain.Exceptions;
using Titan.Domain.Values;

namespace Titan.Domain.Aggregates.Function;

public partial class Function
{
    /// A function the cluster was never told of (no Service name) is deleted here, at once, and gets no ticket
    /// (titan-ops architecture/desired-and-current.md#delete-locally). Any other waits for the delete command, remembering
    /// what the cluster held (titan-ops architecture/desired-and-current.md#forget-on-provider-confirm). Refused while a
    /// deploy or a hostname's add or remove waits, and as a repeat, which the handler recognises first.
    public OperationTicket? Delete()
    {
        if (Status == FunctionStatus.Deleting)
            throw new BusinessException("INVALID_STATUS", "A delete is already in progress for this function.");
        if (IsDeleted)
            throw new BusinessException("INVALID_STATUS", "The function is already deleted.");
        if (Status == FunctionStatus.Deploying)
            throw new BusinessException("INVALID_STATUS", "A deploy is still waiting for this function.");
        // A hostname's add still waiting could run after the delete and leave its claim, mapping and custom hostname
        // behind: a worker that does not run the kind yet leaves the add Pending.
        if (AHostnameIsWaiting)
            throw new BusinessException("INVALID_STATUS", "A hostname of this function is still being added or deleted.");
        if (ExternalId is null)
        {
            Status = FunctionStatus.Deleted;
            return null;
        }
        Guid operationId = Guid.NewGuid();
        Operation = Operation.Asked(operationId, DateTimeOffset.UtcNow, SeenAtRest());
        Status = FunctionStatus.Deleting;
        return OperationTicket.Of(operationId, ExternalId);
    }

    /// The delete command ended Done: the Service and its Secrets are gone from the cluster, and every hostname with them.
    /// Every version's code is now the cleanup job's. Ignored, returning false, when it names another operation than the waiting delete.
    public bool DeleteSucceeded(Guid operationId)
    {
        if (!IsWaitingOn(operationId, FunctionStatus.Deleting))
        {
            return false;
        }
        Operation = Operation.Done();
        Status = FunctionStatus.Deleted;
        foreach (FunctionHostname hostname in _hostnames)
        {
            hostname.EndWithItsFunction();
        }
        return true;
    }

    /// The delete command gave up: the function rests where it was, with the reason, and the next delete is a new
    /// operation. Ignored, returning false, when it names another operation than the waiting delete.
    public bool DeleteFailed(Guid operationId, string? reason, string? detail)
    {
        if (!IsWaitingOn(operationId, FunctionStatus.Deleting))
        {
            return false;
        }
        FunctionStatus resting = RestingStatus();
        Operation = Operation.Failed(reason, detail, DateTimeOffset.UtcNow);
        Status = resting;
        return true;
    }
}
