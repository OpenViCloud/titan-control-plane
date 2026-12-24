namespace Titan.Application.Commands.Compute.Function.Contracts;

// The reconciler's read of one hostname: whether it is there, and the state it read when it is.
public record ObserveFunctionHostnameCommand(Guid FunctionId, Guid HostnameId, bool Exists, string? State = null);
