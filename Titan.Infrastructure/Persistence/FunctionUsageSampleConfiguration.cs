using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Titan.Infrastructure.Persistence;

public class FunctionUsageSampleConfiguration : IEntityTypeConfiguration<FunctionUsageSample>
{
    public void Configure(EntityTypeBuilder<FunctionUsageSample> builder)
    {
        builder.ToTable("function_usage_samples");
        // One count per function and memory per sample time: a batch the worker sends again meets the key and is skipped.
        builder.HasKey(s => new { s.FunctionId, s.MemoryMiB, s.SampledAt });
        builder.Property(s => s.FunctionId).HasColumnName("function_id");
        builder.Property(s => s.TenantId).HasColumnName("tenant_id");
        builder.Property(s => s.MemoryMiB).HasColumnName("memory_mib");
        builder.Property(s => s.SampledAt).HasColumnName("sampled_at");
        builder.Property(s => s.Instances).HasColumnName("instances");

        // No foreign key and no navigation: what the cluster held is billed after the function row is gone, and the
        // window of the meter reads by time.
        builder.HasIndex(s => s.SampledAt);
    }
}
