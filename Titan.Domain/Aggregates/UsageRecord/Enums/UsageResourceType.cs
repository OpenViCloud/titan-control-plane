namespace Titan.Domain.Aggregates.UsageRecord;

public enum UsageResourceType
{
    Compute,
    Disk,
    // VM and volume snapshots, billed per snapshot at a flat rate: Titan does not track a snapshot's
    // size, so there is no GB quantity (UsageRecord.CreateSnapshot).
    Snapshot,
    // The minutes a function's instances were alive and its cron runs ran, at the price of their size (UsageRecord.CreateFunction).
    Function
}
