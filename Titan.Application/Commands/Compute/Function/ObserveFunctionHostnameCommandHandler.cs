using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Services.Compute;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// The reconciler's observation of one hostname (titan-ops architecture/resource-lifecycle.md#callback-routes): what
// Cloudflare and the cluster hold; no request ends here. Authenticated by X-Internal-Token at the endpoint. Locked through
// the function like every lifecycle handler. A hostname the function does not have answers 404 from the function itself.
public class ObserveFunctionHostnameCommandHandler(IFunctionRepository repo)
{
    public async Task HandleAsync(ObserveFunctionHostnameCommand command, CancellationToken ct = default)
    {
        // Parsed before the function is loaded: a malformed report is the worker's bug, whatever the hostname.
        FunctionHostnameStatus? state = null;
        if (command.Exists)
        {
            state = FunctionHostnameReports.ParseState(command.State);
        }

        FunctionAggregate function = await repo.FindByIdForUpdateAsync(command.FunctionId, ct)
            ?? throw new NotFoundException("FUNCTION_NOT_FOUND", "Function not found.");
        if (state != null)
        {
            function.MarkHostnameObserved(command.HostnameId, state.Value);
        }
        else
        {
            function.MarkHostnameNotFound(command.HostnameId);
        }
        await repo.SaveAsync(ct);
    }
}
