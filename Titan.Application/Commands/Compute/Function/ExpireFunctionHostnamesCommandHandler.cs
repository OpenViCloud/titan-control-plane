using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// The function-hostname-expiry job (titan-ops features/ovc-function/design.md#function-custom-domain): every hostname never
// Active and added longer ago than Function.HostnamesExpireUnactivatedAfter is deleted as if the customer asked, so no
// tenant holds a name it cannot point at Titan. Each function is read again under its lock: a hostname that became Active
// or was deleted meanwhile is left. Returns how many it deleted.
public class ExpireFunctionHostnamesCommandHandler(IFunctionRepository repo, IProviderCommandQueue commands, TimeProvider clock)
{
    public const string Job = "function-hostname-expiry";

    public async Task<int> HandleAsync(ExpireFunctionHostnamesCommand command, CancellationToken ct = default)
    {
        DateTimeOffset now = clock.GetUtcNow();
        int expired = 0;
        foreach (FunctionAggregate candidate in await repo.ListWithExpiredHostnamesAsync(now, ct))
        {
            FunctionAggregate? function = await repo.FindByIdForUpdateAsync(candidate.Id, ct);
            if (function == null)
            {
                continue;
            }
            List<FunctionHostname> due = function.Hostnames.Where(h => h.IsExpiredAt(now)).ToList();
            foreach (FunctionHostname hostname in due)
            {
                Guid requestId = function.DeleteHostname(hostname.Id);
                await commands.EnqueueFunctionHostnameDeleteAsync(function, hostname, requestId, ct);
            }
            if (due.Count > 0)
            {
                await repo.SaveAsync(ct);
                expired += due.Count;
            }
        }
        return expired;
    }
}
