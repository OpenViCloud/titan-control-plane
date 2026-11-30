using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Services.Compute;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// Returns nothing (titan-ops architecture/http-contract.md#async-actions-return-202): the worker deploys the running version
// without the key later, and the customer reads the function back. A repeat is answered like the first request.
public class RemoveFunctionKeyCommandHandler(IFunctionRepository repo, ICurrentUser currentUser, IProviderCommandQueue commands)
{
    public async Task HandleAsync(RemoveFunctionKeyCommand command, CancellationToken ct = default)
    {
        Guid tenantId = currentUser.RequireTenantId();
        FunctionAggregate function = await ComputeOwnership.RequireFunctionForUpdateAsync(repo, tenantId, command.FunctionId, ct);

        FunctionKeyChange change = function.RemoveKey();
        if (change.OperationId is Guid operationId)
        {
            await commands.EnqueueFunctionDeployAsync(function, function.GetVersion(function.DeployingVersionId!.Value), operationId, ct);
        }
        if (change.Changed)
        {
            await repo.SaveAsync(ct);
        }
    }
}
