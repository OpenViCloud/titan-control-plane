using Microsoft.EntityFrameworkCore;
using Titan.Domain.Aggregates.FunctionSize;
using Titan.Domain.Repositories;
using Titan.Infrastructure.Persistence;

namespace Titan.Infrastructure.Repositories;

public class FunctionSizeRepository(TitanDbContext db) : IFunctionSizeRepository
{
    // Tracked, unlike ListAllAsync: the admin price change mutates the instance SaveAsync writes.
    public async Task<FunctionSize?> FindByMemoryAsync(int memoryMiB, CancellationToken ct = default) =>
        await db.FunctionSizes.FirstOrDefaultAsync(s => s.MemoryMiB == memoryMiB, ct);

    // Unordered: ListFunctionSizesQueryHandler owns the ordering.
    public async Task<List<FunctionSize>> ListAllAsync(CancellationToken ct = default) =>
        await db.FunctionSizes.AsNoTracking().ToListAsync(ct);

    public Task SaveAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);
}
