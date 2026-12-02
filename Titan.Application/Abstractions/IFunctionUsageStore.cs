namespace Titan.Application.Abstractions;

/// The function instances the worker counted, table core.function_usage_samples (titan-ops features/ovc-function/design.md#function-billing):
/// a read-side table, not an aggregate. The worker sends, every minute, how many instances of each function are alive at
/// each memory, plus the minutes of the cron runs that ended in the minute before; one sample is one minute of each of
/// them, and the function meter sums them over a closed bucket.
public interface IFunctionUsageStore
{
    /// Writes the samples. One whose (FunctionId, MemoryMiB, SampledAt) is already stored is skipped, so a batch sent
    /// again writes nothing.
    Task AddAsync(IReadOnlyList<FunctionUsageReading> samples, CancellationToken ct = default);

    /// The instance-minutes of each (function, memory) sampled in [from, to), with the function's name when its row is
    /// still there. A function the worker sent a sample for is billed whatever became of it afterwards.
    Task<List<FunctionUsageSum>> SumAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    /// Deletes every sample taken before cutoff. Returns the rows removed.
    Task<int> DeleteSampledBeforeAsync(DateTimeOffset cutoff, CancellationToken ct = default);
}

/// Instances of one function at one memory, alive at SampledAt. MemoryMiB is the limit of the pod, the memory the instance
/// holds, which is not always one of the sizes: a version made before them may hold another.
public record FunctionUsageReading(Guid FunctionId, Guid TenantId, int MemoryMiB, DateTimeOffset SampledAt, int Instances);

public record FunctionUsageSum(Guid FunctionId, Guid TenantId, string? FunctionName, int MemoryMiB, int InstanceMinutes);
