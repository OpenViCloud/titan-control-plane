namespace Titan.Application.Queries.Compute.Function.Contracts;

// One line of a function's log: when, the version that printed it (null for a line of none), stdout, stderr, or titan
// for a line Titan writes (a cron run stopped at its timeout), and the text.
public record FunctionLogLineQueryResult(DateTimeOffset Time, Guid? VersionId, string Stream, string Message);
