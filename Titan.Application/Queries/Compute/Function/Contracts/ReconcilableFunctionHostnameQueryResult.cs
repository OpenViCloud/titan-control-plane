namespace Titan.Application.Queries.Compute.Function.Contracts;

// One hostname of a reconcilable function, for the function reconciler to find it on Cloudflare and the cluster and to
// report only what changed: CurrentState is the worker state Titan last knew (FunctionHostname.InstanceStatus), null when
// none is known. Not Deleted and not Failed (a Failed add keeps its status). Internal only
// (titan-ops features/ovc-function/design.md#function-custom-domain).
public record ReconcilableFunctionHostnameQueryResult(Guid Id, string Hostname, string? CurrentState);
