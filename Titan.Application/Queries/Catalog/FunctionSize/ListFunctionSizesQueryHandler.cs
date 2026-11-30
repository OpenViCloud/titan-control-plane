using Titan.Application.Queries.Catalog.FunctionSize.Contracts;
using Titan.Domain.Repositories;

namespace Titan.Application.Queries.Catalog.FunctionSize;

public class ListFunctionSizesQueryHandler(IFunctionSizeRepository repo)
{
    public async Task<List<FunctionSizeQueryResult>> HandleAsync(ListFunctionSizesQuery query, CancellationToken ct = default)
    {
        var sizes = await repo.ListAllAsync(ct);
        return sizes.OrderBy(s => s.MemoryMiB).Select(FunctionSizeQueryResult.From).ToList();
    }
}
