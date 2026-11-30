namespace Titan.Domain.Aggregates.Function;

/// The key a deploy puts on the cluster (titan-ops features/ovc-function/design.md#function-url): its generation, which
/// names the revision, and the SHA-256 of the key, null when the key was removed.
public sealed record FunctionKey(int Generation, string? Sha256);
