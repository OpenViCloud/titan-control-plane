using Microsoft.Extensions.Options;
using Titan.Application.Abstractions;
using Titan.Application.Options;
using Titan.Domain.Aggregates.UsageRecord;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Services.Billing.Metering;

/// Idempotent: a record already present for (function and size, bucket), from a previous tick or another replica, is
/// skipped.
public interface IFunctionMeterService : IMeter;

/// Bills the minutes a function's instances were alive (titan-ops features/ovc-function/design.md#function-billing). Unlike the
/// other meters it reads no state of Titan that its billing depends on (it reads the function's name for the record, with a
/// fallback when the row is gone): a function that scaled to zero has none, and what ran is what the worker
/// counted. At a tick it bills the bucket that has just closed, from the samples taken in it, so a bucket is billed once,
/// whole, by the first tick after it (a sample that reaches Titan after that tick is not billed: under-bill, never
/// over-bill, titan-ops architecture/money-and-wallet.md#append-only-metering).
///
/// Price comes from the size an instance is billed as (FunctionAggregate.BilledSizeOf). A size with no row is a broken
/// catalog, and this meter refuses to bill through it (titan-ops features/billing/metering/design.md#missing-offering).
public class FunctionMeterService(
    IFunctionUsageStore usage,
    IFunctionSizeRepository sizeRepo,
    IUsageRecordRepository usageRepo,
    IOptions<BillingMeterOptions> options) : IFunctionMeterService
{
    /// A sample is read back by no one but this meter, and one bucket is billed by the first tick after it.
    public const int SampleKeptDays = 7;

    public string Name => "Function";

    public async Task<int> RunTickAsync(DateTimeOffset now, CancellationToken ct)
    {
        int intervalMinutes = options.Value.IntervalMinutes;
        DateTimeOffset bucketEnd = UsageBucket.Floor(now, intervalMinutes);
        DateTimeOffset bucket = bucketEnd.AddMinutes(-intervalMinutes);

        List<FunctionUsageSum> sums = await usage.SumAsync(bucket, bucketEnd, ct);
        int inserted = 0;
        if (sums.Count > 0)
        {
            var prices = (await sizeRepo.ListAllAsync(ct)).ToDictionary(s => s.MemoryMiB, s => s.PricePerHour);

            // One record per function at the size it is billed as: a version of a memory that is none of the sizes
            // joins the size above it. Priced before any is written, like the other meters.
            var records = new List<UsageRecord>();
            var billed = sums
                .Select(s => (Sum: s, Size: FunctionAggregate.BilledSizeOf(s.MemoryMiB)
                    ?? throw new InvalidOperationException(
                        $"Function {s.FunctionId} held {s.MemoryMiB} MiB, more than the largest function size. " +
                        "Refusing to bill: that is a data-integrity fault, not a zero price.")))
                .GroupBy(x => (x.Sum.FunctionId, x.Sum.TenantId, x.Size));
            foreach (var group in billed)
            {
                if (!prices.TryGetValue(group.Key.Size, out var unitPricePerHour))
                    throw new InvalidOperationException(
                        $"Function {group.Key.FunctionId} holds the {group.Key.Size} MiB size, which is not in the catalog. " +
                        "Refusing to bill: a missing size is a data-integrity fault, not a zero price.");

                string? name = group.Select(x => x.Sum.FunctionName).FirstOrDefault(n => n != null)
                    ?? group.Key.FunctionId.ToString("N")[..8];
                records.Add(UsageRecord.CreateFunction(
                    group.Key.FunctionId, group.Key.Size, name, group.Key.TenantId, bucket, now, intervalMinutes,
                    group.Sum(x => x.Sum.InstanceMinutes), unitPricePerHour, BillingConstants.DefaultCurrency));
            }

            foreach (var record in records)
            {
                if (await usageRepo.TryInsertAsync(record, ct))
                    inserted++;
            }
        }

        await usage.DeleteSampledBeforeAsync(now.AddDays(-SampleKeptDays), ct);
        return inserted;
    }
}
