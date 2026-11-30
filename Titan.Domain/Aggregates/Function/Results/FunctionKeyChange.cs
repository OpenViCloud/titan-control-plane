namespace Titan.Domain.Aggregates.Function;

/// What asking for a key change gave: the generation the key has (or will have), the operation id of the deploy to
/// enqueue (null when nothing is to be sent: the change is made at once, or it repeats one), and whether the function
/// changed at all (false for a repeat: the key the cluster holds, or the change a waiting deploy already carries).
public sealed record FunctionKeyChange(int Version, Guid? OperationId, bool Changed);
