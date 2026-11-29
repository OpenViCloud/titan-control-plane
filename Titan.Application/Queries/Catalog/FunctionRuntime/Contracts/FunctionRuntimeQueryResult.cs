namespace Titan.Application.Queries.Catalog.FunctionRuntime.Contracts;

/// What a customer sees of a runtime: the name they put in the upload's config, and the last day its language supports it
/// (null when the language names none).
public record FunctionRuntimeQueryResult(string Name, DateOnly? SupportEndsOn);
