namespace Titan.Application.Queries.Compute.Function.Contracts;

// What the function reconciler needs to find the Knative Service in the tenant's namespace and to report only what
// changed, and, for a function at rest, what its CronJob and visibility should be (Desired; null while an operation
// waits or no version runs yet) (titan-ops features/ovc-function/design.md#function-lifecycle), and its custom hostnames, read on the same pass so
// that no other reconciler kind is polled for them. Internal only.
public record ReconcilableFunctionQueryResult(Guid Id, Guid TenantId, string CurrentExistence, ReconcilableFunctionDesiredQueryResult? Desired,
    List<ReconcilableFunctionHostnameQueryResult> Hostnames);

// The running version, its schedule ("" for none), whether the tenant is suspended, and the key generation the function
// holds (the worker compares the revision the Service serves with the version and this generation).
public record ReconcilableFunctionDesiredQueryResult(Guid VersionId, string Schedule, bool Suspended, int KeyGeneration);
