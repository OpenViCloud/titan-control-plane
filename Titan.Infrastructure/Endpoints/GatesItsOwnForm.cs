namespace Titan.Infrastructure.Endpoints;

/// Endpoint metadata: the endpoint reads a form and runs InputGate on its text itself. InputGateMiddleware refuses a form on
/// every other /v1 route (titan-ops architecture/http-contract.md#input-gate).
public sealed record GatesItsOwnForm;
