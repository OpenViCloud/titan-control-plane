using Titan.Domain.Aggregates.FunctionSize;

namespace Titan.Domain.Repositories;

public interface IFunctionSizeRepository
{
    Task<FunctionSize?> FindByMemoryAsync(int memoryMiB, CancellationToken ct = default);
    Task<List<FunctionSize>> ListAllAsync(CancellationToken ct = default);

    /// Shares the DbContext with the other repositories, so an audit row staged alongside a price change
    /// (titan-ops architecture/money-and-wallet.md#price-belongs-to-offering) is written in the same transaction.
    Task SaveAsync(CancellationToken ct = default);
}
