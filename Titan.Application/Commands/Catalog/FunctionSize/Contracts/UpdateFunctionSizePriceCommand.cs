namespace Titan.Application.Commands.Catalog.FunctionSize.Contracts;

/// Admin price change of one function size (titan-ops architecture/money-and-wallet.md#price-belongs-to-offering). Only the price
/// is settable: the sizes are the five of Function.MemorySizesMiB.
public record UpdateFunctionSizePriceCommand(int MemoryMiB, decimal PricePerHour);
