using Titan.Application.Queries.Catalog.FunctionRuntime.Contracts;
using Titan.Domain.Repositories;

namespace Titan.Application.Queries.Catalog.FunctionRuntime;

// The runtimes the upload gate takes today (FunctionRuntime.TakesNewVersionsOn, the same call the upload makes), so the
// form never offers a name the upload would refuse with FUNCTION_RUNTIME_NOT_USABLE. By name, as the repository orders them.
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
