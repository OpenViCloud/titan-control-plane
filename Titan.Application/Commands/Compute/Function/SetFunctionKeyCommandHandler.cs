using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Exceptions;
using Titan.Application.Services.Compute;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// The customer makes the key; Titan keeps its SHA-256 and sends the cluster that, never the key
// (titan-ops features/ovc-function/design.md#function-url). A change reaches the cluster as a deploy of the running version,
// enqueued before the save, and is the function's only when that deploy is done. Not the gate of DeployFunctionCommandHandler
// (runtime on the cluster, image in the registry, secrets): a change the worker then cannot run gives up and burns its
// generation (titan-ops features/ovc-function/design.md#debts).
public class SetFunctionKeyCommandHandler(IFunctionRepository repo, ICurrentUser currentUser, IProviderCommandQueue commands)
{
    public async Task<SetFunctionKeyCommandResult> HandleAsync(SetFunctionKeyCommand command, CancellationToken ct = default)
    {
        Guid tenantId = currentUser.RequireTenantId();
        if (command.Key == null || !FunctionKeySecret.IsWellFormed(command.Key))
        {
            throw new BadRequestException("VALIDATION_ERROR", "A function key is \"ovcf_\" and 43 letters, digits, hyphens or underscores.");
        }
        // Locked, so a key change and a deploy take turns (titan-ops architecture/resource-lifecycle.md#one-key-per-request).
        FunctionAggregate function = await ComputeOwnership.RequireFunctionForUpdateAsync(repo, tenantId, command.FunctionId, ct);

        FunctionKeyChange change = function.SetKey(FunctionKeySecret.HashOf(command.Key));
        if (change.OperationId is Guid operationId)
        {
            await commands.EnqueueFunctionDeployAsync(function, function.GetVersion(function.DeployingVersionId!.Value), operationId, ct);
        }
        if (change.Changed)
        {
            await repo.SaveAsync(ct);
        }
        return new SetFunctionKeyCommandResult(change.Version);
    }
}
