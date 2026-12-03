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

    // The VM price is 85 d to the GiB-hour (the `s` tier, 170 d for 2 GiB); a function is billed twice that, 170 d to the
    // GiB-hour, on the memory of its size, in whole dong (21.25 is 21, 42.5 is 43)
    // (titan-ops features/catalog/design.md#function-sizes). A decision of the catalog.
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
