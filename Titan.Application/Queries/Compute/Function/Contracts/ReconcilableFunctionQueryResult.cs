namespace Titan.Application.Queries.Compute.Function.Contracts;

// What the function reconciler needs to find the Knative Service in the tenant's namespace and to report only what
// changed, and, for a function at rest, what its CronJob and visibility should be (Desired; null while an operation
// waits) (titan-ops features/ovc-function/design.md#function-lifecycle). Internal only.
public record ReconcilableFunctionQueryResult(Guid Id, Guid TenantId, string CurrentExistence, ReconcilableFunctionDesiredQueryResult? Desired);

// The running version, its schedule ("" for none), and whether the tenant is suspended.
public record ReconcilableFunctionDesiredQueryResult(Guid VersionId, string Schedule, bool Suspended);
