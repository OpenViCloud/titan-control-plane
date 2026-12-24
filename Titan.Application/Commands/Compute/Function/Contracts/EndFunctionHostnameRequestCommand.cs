namespace Titan.Application.Commands.Compute.Function.Contracts;

// The report of a hostname request's own command (titan-ops architecture/resource-lifecycle.md#callback-routes). The three
// ids come from the route. Outcome is "Done" or "Failed"; State is what the worker read of the hostname, one of
// WaitingForDns, WaitingForCertificate or Active, or null when it read none.
public record EndFunctionHostnameRequestCommand(
    Guid FunctionId,
    Guid HostnameId,
    Guid RequestId,
    string Outcome,
    string? State = null,
    string? Reason = null,
    string? Detail = null);
