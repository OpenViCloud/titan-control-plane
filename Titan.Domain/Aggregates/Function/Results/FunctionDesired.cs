namespace Titan.Domain.Aggregates.Function;

/// What the reconciler compares the cluster with (titan-ops features/ovc-function/design.md#function-lifecycle): the
/// version that runs, its schedule ("" for none), and whether its CronJob and Service are suspended.
public sealed record FunctionDesired(Guid VersionId, string Schedule, bool Suspended);
