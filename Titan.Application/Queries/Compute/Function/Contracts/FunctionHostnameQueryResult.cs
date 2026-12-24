using System.Text.Json.Serialization;
using Titan.Domain.Aggregates.Function;

namespace Titan.Application.Queries.Compute.Function.Contracts;

// One custom hostname of a function (titan-ops features/ovc-function/design.md#function-custom-domain). CnameTarget is the
// name the customer points a CNAME at, null while no function domain is configured. A command's give-up is the request
// failure, which tells a hostname whose add failed from the others.
public record FunctionHostnameQueryResult(
    Guid Id,
    string Hostname,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] FunctionHostnameStatus Status,
    string? CnameTarget,
    string? RequestFailureReason,
    DateTimeOffset? RequestFailedAt,
    DateTimeOffset CreatedAt)
{
    public static FunctionHostnameQueryResult From(FunctionHostname h, string? cnameTarget) =>
        new(h.Id, h.Hostname.Value, h.Status, cnameTarget, h.Operation.FailureReason, h.Operation.FailedAt, h.CreatedAt);
}
