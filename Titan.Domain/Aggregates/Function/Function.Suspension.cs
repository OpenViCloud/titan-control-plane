namespace Titan.Domain.Aggregates.Function;

public partial class Function
{
    // ---- Suspension (titan-ops features/ovc-function/design.md#function-lifecycle): a suspended tenant's function is off
    // the public gateway with its schedule stopped. A second axis beside the deploy or delete, with one operation of its
    // own at a time; one is asked only while no deploy or delete waits, and the end of either asks the one held back
    // (AskSuspension). A deploy or delete asked while a suspension waits may still reach the cluster first: a deploy keeps
    // what the suspension set (its own field manager), and suspends a CronJob it makes for a Service already off the
    // public gateway.

    /// Whether the function's tenant is suspended: what the cluster should hold.
    public bool Suspended { get; private set; }

    /// What the last suspend or resume asked of the cluster: true after a suspend, false after a resume, false before
    /// either. A suspension is asked only when it differs from Suspended.
    public bool SuspensionSent { get; private set; }

    /// The suspend or resume waiting on its command (which one is SuspensionSent), and the last one that gave up. The
    /// cluster's state is not kept here: the reconciler compares it with DesiredOnTheCluster.
    public FunctionOperation SuspensionOperation { get; private set; } = FunctionOperation.None;

    /// The tenant is suspended. Returns the operation id of the suspend to enqueue, or null when none is to go now: the
    /// cluster already holds it or never heard of the function, or a deploy, a delete or a resume waits, whose end asks
    /// it.
    public Guid? Suspend()
    {
        if (IsDeleted)
        {
            return null;
        }
        Suspended = true;
        if (!SuspensionIsDue)
        {
            return null;
        }
        return SendSuspension();
    }

    /// The tenant is Active again. Returns the operation id of the resume to enqueue, or null, as Suspend.
    public Guid? Resume()
    {
        if (IsDeleted)
        {
            return null;
        }
        Suspended = false;
        if (!SuspensionIsDue)
        {
            return null;
        }
        return SendSuspension();
    }

    /// Asks the suspend or resume the cluster lacks, once an operation ended: returns its operation id, or null when there
    /// is none to ask now.
    public Guid? AskSuspension()
    {
        if (!SuspensionIsDue)
        {
            return null;
        }
        return SendSuspension();
    }

    /// Whether operationId is the suspend or resume the function waits on: the report of it goes to this axis.
    public bool WaitsOnSuspension(Guid operationId) => SuspensionOperation.PendingId == operationId;

    /// The suspend or resume command ended Done: the cluster holds SuspensionSent. Ignored, returning false, when it names
    /// another operation than the waiting one. The caller asks the next one (AskSuspension): the tenant may have moved
    /// again meanwhile.
    public bool SuspensionSucceeded(Guid operationId)
    {
        if (SuspensionOperation.PendingId != operationId)
        {
            return false;
        }
        SuspensionOperation = SuspensionOperation.Done();
        return true;
    }

    /// The suspend or resume command gave up, with the reason; the cluster may hold either. Nothing is asked again until
    /// the tenant moves: the reconciler reports the function not found while its visibility differs from Suspended.
    /// Ignored, returning false, when it names another operation than the waiting one.
    public bool SuspensionFailed(Guid operationId, string? reason, string? detail)
    {
        if (SuspensionOperation.PendingId != operationId)
        {
            return false;
        }
        SuspensionOperation = SuspensionOperation.Failed(reason, detail, DateTimeOffset.UtcNow);
        return true;
    }

    /// What the cluster should hold of the function, for the reconciler: only at rest (no deploy, delete, suspend or
    /// resume waits), with a running version; null otherwise, and the reconciler then reads the Knative Service alone.
    public FunctionDesired? DesiredOnTheCluster()
    {
        bool atRest = !IsWaiting && SuspensionOperation.PendingId == null;
        FunctionVersion? running = _versions.FirstOrDefault(v => v.Id == RunningVersionId);
        if (!atRest || running == null || IsDeleted)
        {
            return null;
        }
        return new FunctionDesired(running.Id, running.Schedule ?? "", Suspended, KeyGeneration);
    }

    /// The cluster lacks Suspended, and nothing holds it back: the function is not gone, and no deploy, delete or
    /// suspension waits.
    private bool SuspensionIsDue =>
        Suspended != SuspensionSent && !IsDeleted && !IsWaiting && SuspensionOperation.PendingId == null;

    /// A function the cluster never heard of (no Service name) has nothing to change: it is recorded as sent without a
    /// command.
    private Guid? SendSuspension()
    {
        SuspensionSent = Suspended;
        if (ExternalId == null)
        {
            return null;
        }
        Guid operationId = Guid.NewGuid();
        SuspensionOperation = SuspensionOperation.Asked(operationId, DateTimeOffset.UtcNow, null);
        return operationId;
    }
}
