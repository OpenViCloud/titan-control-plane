namespace Titan.Domain.Aggregates.Function;

/// What the reconciler compares the cluster with (titan-ops features/ovc-function/design.md#function-lifecycle): the
/// version that runs, its schedule ("" for none), whether its CronJob and Service are suspended, and the key generation
/// the function holds (the committed one, also after the key was removed): the revision the Service serves is named for
/// the version and this generation (titan-ops features/ovc-function/design.md#function-url).
public sealed record FunctionDesired(Guid VersionId, string Schedule, bool Suspended, int KeyGeneration);
