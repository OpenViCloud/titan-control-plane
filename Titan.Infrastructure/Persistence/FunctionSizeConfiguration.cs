using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Titan.Domain.Aggregates.FunctionSize;
using Titan.Domain.Values;

namespace Titan.Infrastructure.Persistence;

public class FunctionSizeConfiguration : IEntityTypeConfiguration<FunctionSize>
{
    public void Configure(EntityTypeBuilder<FunctionSize> builder)
    {
        builder.ToTable("function_sizes");
        // The memory is the key: the five sizes are Function.MemorySizesMiB, and a version names its size by it.
        builder.HasKey(s => s.MemoryMiB);
        builder.Property(s => s.MemoryMiB).HasColumnName("memory_mib").ValueGeneratedNever();
        // NOT NULL: a size without a price would bill its instances zero, silently
        // (titan-ops architecture/money-and-wallet.md#price-belongs-to-offering).
        builder.Property(s => s.PricePerHour)
            .HasColumnName("price_per_hour").HasColumnType("decimal(18,10)").IsRequired();

        SeedSizes(builder);
    }

    // Twice the VM price to the GiB-hour (85 d, the VM `s` tier of 170 d for 2 GiB) on the memory of the size, which covers the
    // sandbox each instance holds on the host (titan-ops features/ovc-function/design.md#function-billing). Whole dong, a
    // decision of the catalog.
    private static void SeedSizes(EntityTypeBuilder<FunctionSize> builder)
    {
        builder.HasData(
            Row(128, 21m),
            Row(256, 43m),
            Row(512, 85m),
            Row(1024, 170m),
            Row(2048, 340m));
    }

    // FunctionSize has a private ctor and a validating factory, so HasData maps by property name.
    private static object Row(int memoryMiB, decimal pricePerHour) => new
    {
        MemoryMiB = memoryMiB,
        PricePerHour = Rate.Of(pricePerHour),
    };
}
