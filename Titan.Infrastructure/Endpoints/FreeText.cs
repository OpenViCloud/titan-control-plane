namespace Titan.Infrastructure.Endpoints;

/// Endpoint metadata: Field, a top-level field of the JSON body or a query parameter, takes any text but a NUL. Why says
/// what keeps it safe, or which risk is accepted (titan-ops architecture/http-contract.md#input-gate).
public sealed record FreeText(string Field, string Why);
