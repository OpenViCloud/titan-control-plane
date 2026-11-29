using Titan.Application.Queries.Catalog.FunctionRuntime.Contracts;
using Titan.Domain.Repositories;

namespace Titan.Application.Queries.Catalog.FunctionRuntime;

// The runtimes the upload takes today (FunctionRuntime.TakesNewVersionsOn, the same call the upload makes: listed, and not
// past its last supported day), so an unlisted or expired runtime is not offered. By name, as the repository orders them.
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
