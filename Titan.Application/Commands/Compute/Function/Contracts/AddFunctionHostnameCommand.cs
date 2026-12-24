namespace Titan.Application.Commands.Compute.Function.Contracts;

// A hostname of the customer's own domain for the function, as typed: the domain writes it in lower case without a trailing
// dot and checks it (CustomHostname.Parse).
public record AddFunctionHostnameCommand(Guid FunctionId, string Hostname);
