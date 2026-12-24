namespace Titan.Application.Commands.Compute.Function.Contracts;

public record DeleteFunctionHostnameCommand(Guid FunctionId, Guid HostnameId);
