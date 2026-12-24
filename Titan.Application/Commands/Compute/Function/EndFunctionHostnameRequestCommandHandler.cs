using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Services;
using Titan.Application.Services.Compute;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// The function worker's report that a hostname request's command ended
// (titan-ops architecture/resource-lifecycle.md#callback-routes). Authenticated by X-Internal-Token at the endpoint, acting
// for no tenant. The hostname is reached through its function, with the function's row locked, the same lock a request on
// the hostname takes (titan-ops architecture/code-structure.md#child-entity). The hostname's status says which operation
// waits; a report the hostname is not waiting on is ignored and still answers 204.
public class EndFunctionHostnameRequestCommandHandler(IFunctionRepository repo)
{
    public async Task HandleAsync(EndFunctionHostnameRequestCommand command, CancellationToken ct = default)
    {
        // Parsed before the function is loaded: a malformed report is the worker's bug, whatever the hostname.
        OperationOutcome outcome = OperationOutcomes.Parse(command.Outcome);
        FunctionHostnameStatus? state = null;
        if (command.State != null)
        {
            state = FunctionHostnameReports.ParseState(command.State);
        }

        FunctionAggregate function = await repo.FindByIdForUpdateAsync(command.FunctionId, ct)
            ?? throw new NotFoundException("FUNCTION_NOT_FOUND", "Function not found.");
        FunctionHostname hostname = function.Hostnames.FirstOrDefault(h => h.Id == command.HostnameId)
            ?? throw new NotFoundException("FUNCTION_HOSTNAME_NOT_FOUND", "Hostname not found.");

        bool ended;
        if (hostname.Status == FunctionHostnameStatus.Deleting)
        {
            if (outcome == OperationOutcome.Done)
            {
                ended = function.HostnameDeleteSucceeded(hostname.Id, command.RequestId);
            }
            else
            {
                ended = function.HostnameDeleteFailed(hostname.Id, command.RequestId, state, command.Reason, command.Detail);
            }
        }
        else if (outcome == OperationOutcome.Done)
        {
            ended = function.HostnameCreateSucceeded(hostname.Id, command.RequestId, state);
        }
        else
        {
            ended = function.HostnameCreateFailed(hostname.Id, command.RequestId, state, command.Reason, command.Detail);
        }
        if (!ended)
        {
            return;
        }
        await repo.SaveAsync(ct);
    }
}
