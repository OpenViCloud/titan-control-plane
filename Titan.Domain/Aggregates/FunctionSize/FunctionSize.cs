using Titan.Domain.Aggregates.Function;
using Titan.Domain.Model;
using Titan.Domain.Values;

namespace Titan.Domain.Aggregates.FunctionSize;

// The price of one size a function takes (titan-ops features/ovc-function/design.md#function-billing), keyed by the
// memory the customer picks: the sizes themselves are Function.MemorySizesMiB, a constant, and the CPU goes with the
// memory (Function.CpuMillicoresOf), so the row holds only the price. A size without a row bills a running instance
// nothing, silently, so the meter refuses to bill through one (titan-ops features/billing/metering/design.md#missing-offering).
public class FunctionSize : IAggregateRoot
{
    public int MemoryMiB { get; private set; }

    /// VND per hour an instance of this size is alive (titan-ops architecture/money-and-wallet.md#rate-value-object).
    public Rate PricePerHour { get; private set; } = default!;

    private FunctionSize() { }

    public static FunctionSize Create(int memoryMiB, decimal pricePerHour)
    {
        if (!Function.Function.IsAMemorySize(memoryMiB))
            throw new ArgumentException("memoryMiB must be one of the function sizes", nameof(memoryMiB));
        ValidatePrice(pricePerHour);

        return new FunctionSize { MemoryMiB = memoryMiB, PricePerHour = Rate.Of(pricePerHour) };
    }

    /// Does not rewrite anything already billed: usage records hold the unit price they were collected at
    /// (titan-ops architecture/money-and-wallet.md#invoice-frozen-snapshot). The caller records the change as an AdminAuditLog row.
    public void ChangePrice(decimal pricePerHour)
    {
        ValidatePrice(pricePerHour);
        PricePerHour = Rate.Of(pricePerHour);
    }

    // A size priced at zero holds a microVM and bills nothing; guarded here so no path (API, seed, migration) makes one.
    private static void ValidatePrice(decimal pricePerHour)
    {
        if (pricePerHour <= 0)
            throw new ArgumentException("pricePerHour must be > 0", nameof(pricePerHour));
    }
}
