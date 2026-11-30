namespace Titan.Domain.Aggregates.UsageRecord;

/// The bucket an instant falls in: the width of the approximation of metering
/// (titan-ops architecture/money-and-wallet.md#append-only-metering).
public static class UsageBucket
{
    /// e.g. with a 10-minute interval, 09:07 and 09:03 both floor to 09:00. Two ticks in the same window
    /// collide on (resource_type, resource_id, bucket) and the second insert is a no-op.
    public static DateTimeOffset Floor(DateTimeOffset at, int intervalMinutes)
    {
        var utc = at.ToUniversalTime();
        var totalMinutes = utc.Hour * 60 + utc.Minute;
        var flooredTotalMinutes = totalMinutes - (totalMinutes % intervalMinutes);
        return new DateTimeOffset(
            utc.Year, utc.Month, utc.Day, flooredTotalMinutes / 60, flooredTotalMinutes % 60, 0, TimeSpan.Zero);
    }
}
