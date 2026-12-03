using Titan.Domain.Model;
using Titan.Domain.Values;

namespace Titan.Domain.Aggregates.UsageRecord;

/// One bucket of one resource, never updated (titan-ops architecture/money-and-wallet.md#append-only-metering). A missed
/// tick under-bills and never over-bills; that approximation is intended.
public class UsageRecord : IAggregateRoot
{
    public Guid Id { get; private set; }
    public UsageResourceType ResourceType { get; private set; }
    public Guid ResourceId { get; private set; }                 // VmId, VolumeId or snapshot id, per ResourceType
    public string ResourceName { get; private set; } = default!; // snapshot at collection time
    public Guid TenantId { get; private set; }
    public DateTimeOffset Bucket { get; private set; }           // floor(CollectedAt, IntervalMinutes), UTC
    public int IntervalMinutes { get; private set; }
    public int Quantity { get; private set; }                    // SizeGb for Disk, 1 for Snapshot, 0 for Compute
    public string UsageType { get; private set; } = default!;    // "RUNNING_VM" | "ALLOCATED_STORAGE" | "SNAPSHOT_STORAGE"
    /// Copied at collect time: this is where price history lives, so changing an offering's price never
    /// reaches back (titan-ops architecture/money-and-wallet.md#price-belongs-to-offering).
    public Rate UnitPricePerHour { get; private set; } = default!;
    /// The raw product for this one interval (rate × hours × quantity), not rounded: VND becomes whole once, on an invoice
    /// line (TotalVnd, titan-ops architecture/money-and-wallet.md#round-once).
    public decimal Cost { get; private set; }
    public string Currency { get; private set; } = default!;
    public DateTimeOffset CollectedAt { get; private set; }

    /// A record lives this many days, then the retention pass deletes it; an issued invoice keeps its own copy of the
    /// amounts (titan-ops features/billing/metering/design.md#usage-retention). The delete and the month rule read this
    /// one number, so a month that may be read has lost no bucket.
    public const int KeptDays = 90;

    private UsageRecord() { }

    /// The first bucket still kept at `now`: every record before it is deleted.
    public static DateTimeOffset KeptFrom(DateTimeOffset now)
    {
        return now.ToUniversalTime().AddDays(-KeptDays);
    }

    /// A month may be read or billed only while every bucket of it is kept: its first instant (UTC) is not before the
    /// mark. The caller that receives the month throws (BillingInput.EnsureKeptMonth).
    public static bool IsAKeptMonth(int year, int month, DateTimeOffset now)
    {
        var firstInstant = new DateTimeOffset(year, month, 1, 0, 0, 0, TimeSpan.Zero);
        return firstInstant >= now.ToUniversalTime().AddDays(-KeptDays);
    }

    public static UsageRecord CreateCompute(
        Guid vmId, string vmName, Guid tenantId, DateTimeOffset collectedAt, int intervalMinutes,
        Rate unitPricePerHour, string currency)
    {
        return new UsageRecord
        {
            Id = Guid.NewGuid(),
            ResourceType = UsageResourceType.Compute,
            ResourceId = vmId,
            ResourceName = vmName,
            TenantId = tenantId,
            Bucket = FloorToBucket(collectedAt, intervalMinutes),
            IntervalMinutes = intervalMinutes,
            Quantity = 0,
            UsageType = "RUNNING_VM",
            UnitPricePerHour = unitPricePerHour,
            Cost = RawCost(unitPricePerHour, intervalMinutes, quantity: 1),
            Currency = currency,
            CollectedAt = collectedAt
        };
    }

    public static UsageRecord CreateDisk(
        Guid volumeId, string volumeName, Guid tenantId, DateTimeOffset collectedAt, int intervalMinutes,
        int sizeGb, Rate unitPricePerHour, string currency)
    {
        return new UsageRecord
        {
            Id = Guid.NewGuid(),
            ResourceType = UsageResourceType.Disk,
            ResourceId = volumeId,
            ResourceName = volumeName,
            TenantId = tenantId,
            Bucket = FloorToBucket(collectedAt, intervalMinutes),
            IntervalMinutes = intervalMinutes,
            Quantity = sizeGb,
            UsageType = "ALLOCATED_STORAGE",
            UnitPricePerHour = unitPricePerHour,
            Cost = RawCost(unitPricePerHour, intervalMinutes, sizeGb),
            Currency = currency,
            CollectedAt = collectedAt
        };
    }

    /// Titan tracks no snapshot size, so this bills a flat per-snapshot rate (from SnapshotOffering) pro-rated
    /// to the interval, not per GB.
    public static UsageRecord CreateSnapshot(
        Guid snapshotId, string snapshotName, Guid tenantId, DateTimeOffset collectedAt,
        int intervalMinutes, Rate unitPricePerHour, string currency)
    {
        return new UsageRecord
        {
            Id = Guid.NewGuid(),
            ResourceType = UsageResourceType.Snapshot,
            ResourceId = snapshotId,
            ResourceName = snapshotName,
            TenantId = tenantId,
            Bucket = FloorToBucket(collectedAt, intervalMinutes),
            IntervalMinutes = intervalMinutes,
            Quantity = 1,
            UsageType = "SNAPSHOT_STORAGE",
            UnitPricePerHour = unitPricePerHour,
            Cost = RawCost(unitPricePerHour, intervalMinutes, quantity: 1),
            Currency = currency,
            CollectedAt = collectedAt
        };
    }

    /// The minutes one function's instances were alive in one bucket at one size (titan-ops features/ovc-function/design.md#function-billing):
    /// a sample is one minute of every instance it counts (and the minutes of the cron runs that ended), so InstanceMinutes is their sum over the bucket, and the cost is
    /// the price of the hour times them, over 60. The resource is the function at that size, not the function: a bucket that held
    /// two sizes (a deploy that changed it) is two records, each at its own price, and an invoice has a line for each.
    public static UsageRecord CreateFunction(
        Guid functionId, int memoryMiB, string functionName, Guid tenantId, DateTimeOffset bucket,
        DateTimeOffset collectedAt, int intervalMinutes, int instanceMinutes, Rate unitPricePerHour, string currency)
    {
        return new UsageRecord
        {
            Id = Guid.NewGuid(),
            ResourceType = UsageResourceType.Function,
            ResourceId = FunctionUsageResource.IdOf(functionId, memoryMiB),
            ResourceName = FunctionUsageResource.NameOf(functionName, memoryMiB),
            TenantId = tenantId,
            Bucket = FloorToBucket(bucket, intervalMinutes),
            IntervalMinutes = intervalMinutes,
            Quantity = instanceMinutes,
            UsageType = "FUNCTION_INSTANCE",
            UnitPricePerHour = unitPricePerHour,
            Cost = RawCost(unitPricePerHour, instanceMinutes, quantity: 1),
            Currency = currency,
            CollectedAt = collectedAt
        };
    }

    /// Multiplied out before the one division by 60, so a price that divides evenly stays exact (10/60 h is a repeating
    /// decimal); kept to the 10 places of the cost column, so the value in memory is the value stored.
    private static decimal RawCost(Rate unitPricePerHour, int intervalMinutes, int quantity)
    {
        decimal product = unitPricePerHour * (intervalMinutes * (decimal)quantity) / 60m;
        return Math.Round(product, 10, MidpointRounding.AwayFromZero);
    }

    /// Whole VND for a set of records — one invoice line — rounded half away from zero once, on the sum. Rounding each
    /// record instead billed a 1 GB volume (0.26 ₫ a record) and every snapshot (0.3 ₫) at nothing
    /// (titan-ops architecture/money-and-wallet.md#round-once).
    public static long TotalVnd(IEnumerable<UsageRecord> records)
    {
        decimal raw = records.Sum(r => r.Cost);
        return (long)Math.Round(raw, MidpointRounding.AwayFromZero);
    }

    private static DateTimeOffset FloorToBucket(DateTimeOffset at, int intervalMinutes) =>
        UsageBucket.Floor(at, intervalMinutes);
}
