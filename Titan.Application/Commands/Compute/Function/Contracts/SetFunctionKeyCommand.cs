namespace Titan.Application.Commands.Compute.Function.Contracts;

// The route carries the function, the body (SetFunctionKeyBody, next to the endpoint) the key the customer made.
public record SetFunctionKeyCommand(Guid FunctionId, string Key)
{
    // A record prints every property: the key must never reach a log through ToString.
    protected virtual bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"FunctionId = {FunctionId}, Key = ***");
        return true;
    }
}
