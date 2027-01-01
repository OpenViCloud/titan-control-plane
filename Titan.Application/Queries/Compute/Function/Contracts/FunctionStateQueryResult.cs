namespace Titan.Application.Queries.Compute.Function.Contracts;

// One function the worker found on its cluster, as Titan records it: the worker removes what is left of a Deleted one
// (titan-ops features/ovc-function/design.md#leftover-sweep). Internal only.
public record FunctionStateQueryResult(Guid Id, string Status);
