using Titan.Application.Queries.Catalog.FunctionRuntime.Contracts;
using Titan.Domain.Repositories;

namespace Titan.Application.Queries.Catalog.FunctionRuntime;

// The runtimes for which FunctionRuntime.TakesNewVersionsOn holds today: listed, and not past their last supported day.
// By name, as the repository orders them.
public class ListFunctionRuntimesQueryHandler(IFunctionRuntimeRepository repo, TimeProvider clock)
{
    public async Task<List<FunctionRuntimeQueryResult>> HandleAsync(ListFunctionRuntimesQuery query, CancellationToken ct = default)
    {
        DateOnly today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var runtimes = await repo.ListAllAsync(ct);
        return runtimes
            .Where(r => r.TakesNewVersionsOn(today))
            .Select(r => new FunctionRuntimeQueryResult(r.Name, r.SupportEndsOn))
            .ToList();
    }
}
