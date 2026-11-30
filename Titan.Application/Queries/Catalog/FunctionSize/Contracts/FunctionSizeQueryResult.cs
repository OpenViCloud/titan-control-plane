using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;
using FunctionSizeAggregate = Titan.Domain.Aggregates.FunctionSize.FunctionSize;

namespace Titan.Application.Queries.Catalog.FunctionSize.Contracts;

public record FunctionSizeQueryResult(
    int MemoryMiB,
    int CpuMillicores,
    // VND per hour an instance of this size is alive, in the shortest form of the same value
    // (titan-ops features/catalog/design.md#whole-vnd-prices).
    decimal PricePerHour)
{
    public static FunctionSizeQueryResult From(FunctionSizeAggregate s) =>
        new(s.MemoryMiB, FunctionAggregate.CpuMillicoresOf(s.MemoryMiB), PriceListNumber.WithoutTrailingZeros(s.PricePerHour.PerUnit));
}
