namespace Titan.Application.Commands.Compute.Function.Contracts;

// The generation the key has, or will have once the deploy that carries it is done
// (titan-ops architecture/http-contract.md#create-returns-id).
public record SetFunctionKeyCommandResult(int Version);
