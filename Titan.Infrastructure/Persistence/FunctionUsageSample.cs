namespace Titan.Infrastructure.Persistence;

/// <summary>
/// Not a domain aggregate: one row of the instances (and cron-run minutes) the worker counted (titan-ops features/ovc-function/design.md#function-billing).
/// Written by the worker's batch, summed by the function meter, deleted by the meter after seven days.
/// </summary>
public class FunctionUsageSample
{
    public Guid FunctionId { get; set; }
    public Guid TenantId { get; set; }
    public int MemoryMiB { get; set; }
    public DateTimeOffset SampledAt { get; set; }
    public int Instances { get; set; }
}
