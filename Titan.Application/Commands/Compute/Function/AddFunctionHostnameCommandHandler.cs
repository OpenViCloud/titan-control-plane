using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Application.Services.Compute;
using Titan.Application.Services.Platform.Tenant;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;
using Titan.Domain.Values;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// A custom hostname for a function (titan-ops features/ovc-function/design.md#function-custom-domain): the name checked by
// the domain, the tenant's count under the lock of every function of the tenant, so two adds take turns and the second
// counts the first, and the name free over every tenant. Two tenants adding one name at once both pass the read; the
// unique index lets one commit and ErrorStatus answers the other as a name taken.
public class AddFunctionHostnameCommandHandler(IFunctionRepository repo, ICurrentUser currentUser, IProviderCommandQueue commands)
{
    public async Task<AddFunctionHostnameCommandResult> HandleAsync(AddFunctionHostnameCommand command, CancellationToken ct = default)
    {
        Guid tenantId = currentUser.RequireTenantId();
        CustomHostname hostname = CustomHostname.Parse(command.Hostname);
        // Every function of the tenant locked, then this one, tracked: the same object when it is among them, else a Deleted
        // one, which the domain refuses. 404 for a function of another tenant or none.
        List<FunctionAggregate> functions = await repo.LockByTenantAsync(tenantId, ct);
        FunctionAggregate function = await ComputeOwnership.RequireFunctionForUpdateAsync(repo, tenantId, command.FunctionId, ct);

        int held = functions.Sum(f => f.Hostnames.Count(h => h.OccupiesQuota));
        TenantQuotaGate.EnsureFunctionHostnameRoom(held);

        if (await repo.HostnameIsHeldAsync(hostname, ct))
        {
            throw new ConflictException("FUNCTION_HOSTNAME_TAKEN", "The hostname is already on a function.");
        }

        Guid hostnameId = Guid.NewGuid();
        OperationTicket ticket = function.AddHostname(hostnameId, hostname);
        FunctionHostname added = function.Hostnames.Single(h => h.Id == hostnameId);
        await commands.EnqueueFunctionHostnameCreateAsync(function, added, ticket.OperationId, ct);
        await repo.SaveAsync(ct);
        return new AddFunctionHostnameCommandResult(hostnameId);
    }
}
