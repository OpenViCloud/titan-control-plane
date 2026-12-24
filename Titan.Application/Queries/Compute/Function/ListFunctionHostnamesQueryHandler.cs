using Titan.Application.Abstractions;
using Titan.Application.Options;
using Titan.Application.Queries.Compute.Function.Contracts;
using Titan.Application.Services.Compute;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Queries.Compute.Function;

// The hostnames of one function of the caller's tenant, not Deleted, oldest first.
public class ListFunctionHostnamesQueryHandler(IFunctionRepository repo, ICurrentUser currentUser, FunctionUrlOptions urls)
{
    public async Task<List<FunctionHostnameQueryResult>> HandleAsync(ListFunctionHostnamesQuery query, CancellationToken ct = default)
    {
        FunctionAggregate function = await ComputeOwnership.RequireFunctionAsync(repo, currentUser.RequireTenantId(), query.FunctionId, ct);
        string? cnameTarget = urls.CustomHostnameTarget;
        return function.Hostnames
            .Where(h => !h.IsDeleted)
            .OrderBy(h => h.CreatedAt)
            .Select(h => FunctionHostnameQueryResult.From(h, cnameTarget))
            .ToList();
    }
}
