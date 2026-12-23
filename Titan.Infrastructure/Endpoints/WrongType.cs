namespace Titan.Infrastructure.Endpoints;

/// What a caller reads when a value cannot become the type its field takes (titan-ops
/// architecture/http-contract.md#error-envelope).
public static class WrongType
{
    /// path is the JSON reader's: "$" or null when the body as a whole is the problem, an empty one included.
    public static string OfJson(string? path) =>
        path is null or "$"
            ? "The body is empty or is not a JSON object with the fields this route takes."
            : $"The value at '{path}' is not of the type this field takes.";

    /// name is a query parameter that the request type declares.
    public static string OfParameter(string name) => $"The value of '{name}' is not of the type this parameter takes.";
}
