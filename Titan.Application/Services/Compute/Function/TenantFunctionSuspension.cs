using Titan.Application.Abstractions;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Services.Compute.Function;

/// A tenant's suspension reaches its functions (titan-ops architecture/tenancy-and-admin.md#tenant-isolation): the
/// public gateway and the schedule are not Titan's to gate, so each function not deleted is asked a suspend, or a resume
/// once the tenant is Active again, held back while a deploy, a delete or the other one waits (Function.Suspend). The
/// rows are locked; the caller saves them with the tenant, the commands enqueued before.
public class TenantFunctionSuspension(IFunctionRepository functions, IProviderCommandQueue commands)
{
    public Task SuspendAsync(Guid tenantId, CancellationToken ct = default) =>
        MoveAsync(tenantId, f => f.Suspend(), ct);

    public Task ResumeAsync(Guid tenantId, CancellationToken ct = default) =>
        MoveAsync(tenantId, f => f.Resume(), ct);

    private async Task MoveAsync(Guid tenantId, Func<FunctionAggregate, Guid?> move, CancellationToken ct)
    {
        foreach (FunctionAggregate function in await functions.LockByTenantAsync(tenantId, ct))
        {
            if (move(function) is Guid requestId)
            {
                await commands.EnqueueFunctionSuspensionAsync(function, requestId, ct);
            }
        }
    }
}
