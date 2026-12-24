using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Services.Compute;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// The hostname stays until the worker reports it removed from Cloudflare and the cluster
// (titan-ops architecture/desired-and-current.md#forget-on-provider-confirm); its name is free once it is Deleted.
public class DeleteFunctionHostnameCommandHandler(IFunctionRepository repo, ICurrentUser currentUser, IProviderCommandQueue commands)
{
    public async Task HandleAsync(DeleteFunctionHostnameCommand command, CancellationToken ct = default)
    {
        Guid tenantId = currentUser.RequireTenantId();
        // Locked, so two deletes take turns and the second sees the first waiting
        // (titan-ops architecture/resource-lifecycle.md#one-key-per-request).
        FunctionAggregate function = await ComputeOwnership.RequireFunctionForUpdateAsync(repo, tenantId, command.FunctionId, ct);
        FunctionHostname hostname = function.Hostnames.FirstOrDefault(h => h.Id == command.HostnameId)
            ?? throw new NotFoundException("FUNCTION_HOSTNAME_NOT_FOUND", "Hostname not found.");

        // A repeat is answered like the first request: nothing written, nothing sent
        // (titan-ops architecture/intent-and-observation.md#domain-refuses-a-repeat).
        if (hostname.IsDeletedOrDeleting)
        {
            return;
        }

        Guid requestId = function.DeleteHostname(hostname.Id);
        await commands.EnqueueFunctionHostnameDeleteAsync(function, hostname, requestId, ct);
        await repo.SaveAsync(ct);
    }
}
