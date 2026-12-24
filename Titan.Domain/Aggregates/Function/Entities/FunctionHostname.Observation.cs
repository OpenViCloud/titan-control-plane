namespace Titan.Domain.Aggregates.Function;

public partial class FunctionHostname
{
    // ---- Observation (titan-ops architecture/intent-and-observation.md#observation-converges): the status at rest or only the
    // state seen while an operation waits; throws only for a state the worker does not read (the callback refuses it
    // first), ends no operation (titan-ops architecture/resource-lifecycle.md#invariants). A Failed add keeps its status, as a
    // firewall rule's does, until the customer deletes it.

    /// The reconciler read the hostname. While an operation waits the status stays and only the state seen is recorded.
    internal void MarkObserved(FunctionHostnameStatus status)
    {
        EnsureAWorkerStatus(status);
        if (IsDeleted || Status == FunctionHostnameStatus.Failed) return;
        if (IsWaiting)
        {
            Operation = Operation.Saw(status);
        }
        else
        {
            Operation = Operation.Saw(null);
            Status = status;
            NoteWhenActive();
        }
    }

    /// The reconciler did not find the hostname. Never Deleted: only a remove's Done confirms that
    /// (titan-ops architecture/desired-and-current.md#existence-axis).
    internal void MarkNotFound()
    {
        if (IsDeleted || Status == FunctionHostnameStatus.Failed) return;
        Operation = Operation.Saw(null);
        if (!IsWaiting)
        {
            Status = FunctionHostnameStatus.NotFound;
        }
    }
}
