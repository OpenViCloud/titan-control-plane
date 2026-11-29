namespace Titan.Application.Queries.Compute.Function.Contracts;

// Since and Limit as the endpoint validated them; absent reads the last hour, a hundred lines.
public record GetFunctionLogsQuery(Guid FunctionId, DateTimeOffset? Since, int? Limit);
