namespace Titan.Application.Queries.Compute.Function.Contracts;

public record ListFunctionStatesQuery(string ClusterId, IReadOnlyCollection<Guid> FunctionIds);
