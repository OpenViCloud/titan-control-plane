using Titan.Application.Abstractions;

namespace Titan.Tests.Fakes;

// The function usage table in memory, for handler and meter tests. FunctionUsageSampleDbTests measures the same answers on
// Postgres.
public class FakeFunctionUsageStore : IFunctionUsageStore
{
    private readonly Dictionary<Guid, string> _names = [];

    public List<FunctionUsageReading> Readings { get; } = [];
    public List<DateTimeOffset> DeletedBefore { get; } = [];
    public int AddCalls { get; private set; }

    public void NameFunction(Guid functionId, string name) => _names[functionId] = name;

    public Task AddAsync(IReadOnlyList<FunctionUsageReading> samples, CancellationToken ct = default)
    {
        AddCalls++;
        foreach (FunctionUsageReading sample in samples)
        {
            if (!Readings.Any(r => r.FunctionId == sample.FunctionId && r.MemoryMiB == sample.MemoryMiB && r.SampledAt == sample.SampledAt))
            {
                Readings.Add(sample);
            }
        }
        return Task.CompletedTask;
    }

    public Task<List<FunctionUsageSum>> SumAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        List<FunctionUsageSum> sums = Readings
            .Where(r => r.SampledAt >= from && r.SampledAt < to)
            .GroupBy(r => (r.FunctionId, r.TenantId, r.MemoryMiB))
            .Select(g => new FunctionUsageSum(
                g.Key.FunctionId, g.Key.TenantId, _names.GetValueOrDefault(g.Key.FunctionId), g.Key.MemoryMiB, g.Sum(r => r.Instances)))
            .ToList();
        return Task.FromResult(sums);
    }

    public Task<int> DeleteSampledBeforeAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        DeletedBefore.Add(cutoff);
        return Task.FromResult(Readings.RemoveAll(r => r.SampledAt < cutoff));
    }
}
