using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Services;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// The function worker's report that a function request's command ended
// (titan-ops architecture/resource-lifecycle.md#callback-routes). Authenticated by X-Internal-Token at the endpoint,
// acting for no tenant. The row is locked so a request made meanwhile is ordered before or after this report. A report
// the function is not waiting on is ignored and still answers 204: the worker has nothing to retry. A suspend or resume
// is the request of its own axis; once a report ends any request, the suspension it held back is asked, in the same save
// (titan-ops features/ovc-function/design.md#function-lifecycle).
public class EndFunctionRequestCommandHandler(IFunctionRepository repo, IProviderCommandQueue commands)
{
    public async Task HandleAsync(EndFunctionRequestCommand command, CancellationToken ct = default)
    {
        // Parsed before the function is loaded: a malformed report is the worker's bug, whatever the function.
        OperationOutcome outcome = OperationOutcomes.Parse(command.Outcome);

        FunctionAggregate function = await repo.FindByIdForUpdateAsync(command.FunctionId, ct)
            ?? throw new NotFoundException("FUNCTION_NOT_FOUND", "Function not found.");

        // The suspension's request first; else the status says which operation waits, and a report of the other one
        // names an id not waiting and is ignored.
        bool ended;
        if (function.WaitsOnSuspension(command.RequestId))
        {
            if (outcome == OperationOutcome.Done)
            {
                ended = function.SuspensionSucceeded(command.RequestId);
            }
            else
            {
                ended = function.SuspensionFailed(command.RequestId, command.Reason, command.Detail);
            }
        }
        else if (function.Status == FunctionStatus.Deleting)
        {
            if (outcome == OperationOutcome.Done)
            {
                ended = function.DeleteSucceeded(command.RequestId);
            }
            else
            {
                ended = function.DeleteFailed(command.RequestId, command.Reason, command.Detail);
            }
        }
        else if (outcome == OperationOutcome.Done)
        {
            ended = function.DeploySucceeded(command.RequestId, command.ExternalId);
        }
        else
        {
            ended = function.DeployFailed(command.RequestId, command.ExternalId, command.Reason, command.Detail);
        }
        if (!ended)
        {
            return;
        }

        if (function.AskSuspension() is Guid suspension)
        {
            await commands.EnqueueFunctionSuspensionAsync(function, suspension, ct);
        }
        await repo.SaveAsync(ct);
    }
}
