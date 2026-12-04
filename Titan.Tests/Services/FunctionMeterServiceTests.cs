using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Options;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Billing.UsageRecord;
using Titan.Application.Commands.Billing.UsageRecord.Contracts;
using Titan.Application.Options;
using Titan.Application.Services.Billing;
using Titan.Application.Services.Billing.Metering;
using Titan.Domain.Aggregates.FunctionSize;
using Titan.Domain.Aggregates.UsageRecord;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

// The function meter bills the minutes a function's instances were alive, from the samples of every bucket that closed in
// the hour before the tick (titan-ops features/ovc-function/design.md#function-billing, features/billing/metering/design.md#meters).
public class FunctionMeterServiceTests
{
    private static readonly Guid TenantId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid FunctionA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid FunctionB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    // A tick of a 10-minute meter: the last bucket that closed is 09:00 to 09:10.
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 9, 10, 4, TimeSpan.Zero);
    private static readonly DateTimeOffset Bucket = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeFunctionUsageStore _usage = new();
    private readonly StubSizes _sizes = new(
        FunctionSize.Create(256, 39m), FunctionSize.Create(512, 60m),
        FunctionSize.Create(1024, 102m), FunctionSize.Create(2048, 187m));
    private readonly FakeUsageRecordRepository _records = new();

    private FunctionMeterService Meter(int intervalMinutes = 10) => new(
        _usage, _sizes, _records, Options.Create(new BillingMeterOptions { IntervalMinutes = intervalMinutes }));

    private void Count(Guid functionId, int memoryMiB, int minute, int instances) =>
        _usage.Readings.Add(new FunctionUsageReading(functionId, TenantId, memoryMiB, Bucket.AddMinutes(minute).AddSeconds(30), instances));

    [Fact]
    public async Task ABucketThatClosed_IsBilledAsTheInstanceMinutesOfItsSamples_AtThePriceOfTheirSize()
    {
        _usage.NameFunction(FunctionA, "api");
        for (int minute = 0; minute < 10; minute++)
            Count(FunctionA, 1024, minute, minute < 4 ? 2 : 1);   // 4 minutes with 2 instances, 6 with 1: 14 instance-minutes

        int inserted = await Meter().RunTickAsync(Now, default);

        Assert.Equal(1, inserted);
        UsageRecord record = Assert.Single(_records.All);
        Assert.Equal(UsageResourceType.Function, record.ResourceType);
        Assert.Equal(Bucket, record.Bucket);                       // the bucket that closed, not the one the tick is in
        Assert.Equal(14, record.Quantity);
        Assert.Equal(102m, record.UnitPricePerHour.PerUnit);
        Assert.Equal(23.8m, record.Cost);                           // 102 d an hour x 14 / 60
        Assert.Equal("api (1024 MiB)", record.ResourceName);
        Assert.Equal(TenantId, record.TenantId);
        Assert.Equal(BillingConstants.DefaultCurrency, record.Currency);
        Assert.Equal(FunctionUsageResource.IdOf(FunctionA, 1024), record.ResourceId);
    }

    [Fact]
    public async Task TheBucketTheTickIsIn_IsNotBilledYet_ItsSamplesWaitForTheTickAfterIt()
    {
        _usage.Readings.Add(new FunctionUsageReading(FunctionA, TenantId, 256, Bucket.AddMinutes(10).AddSeconds(5), 1));

        int inserted = await Meter().RunTickAsync(Now, default);

        Assert.Equal(0, inserted);
        Assert.Empty(_records.All);
    }

    [Fact]
    public async Task ASecondTickOfTheSameBucket_IsANoOp()
    {
        Count(FunctionA, 256, 0, 1);
        await Meter().RunTickAsync(Now, default);

        int again = await Meter().RunTickAsync(Now.AddSeconds(30), default);

        Assert.Equal(0, again);
        Assert.Single(_records.All);
    }

    [Fact]
    public async Task AFunctionWithNoSampleInTheBucket_CostsNothing_NoRecordAtAll()
    {
        Count(FunctionA, 256, 0, 1);
        _usage.Readings.Add(new FunctionUsageReading(FunctionB, TenantId, 256, Bucket.AddMinutes(-70), 1));   // before the hour the tick looks back on

        await Meter().RunTickAsync(Now, default);

        UsageRecord record = Assert.Single(_records.All);
        Assert.Equal(FunctionUsageResource.IdOf(FunctionA, 256), record.ResourceId);
    }

    [Fact]
    public async Task TwoSizesOfOneFunctionInOneBucket_AreTwoRecords_EachAtItsOwnPrice()
    {
        Count(FunctionA, 256, 0, 1);
        Count(FunctionA, 512, 5, 1);

        int inserted = await Meter().RunTickAsync(Now, default);

        Assert.Equal(2, inserted);
        Assert.Equal(new[] { 39m, 60m }, _records.All.OrderBy(r => r.UnitPricePerHour.PerUnit).Select(r => r.UnitPricePerHour.PerUnit).ToArray());
        Assert.Equal(2, _records.All.Select(r => r.ResourceId).Distinct().Count());
    }

    [Fact]
    public async Task AMemoryThatIsNoSize_IsBilledAsTheSizeAboveIt_JoiningThatSizesRecord()
    {
        Count(FunctionA, 384, 0, 1);    // a version from before the sizes
        Count(FunctionA, 512, 3, 2);

        await Meter().RunTickAsync(Now, default);

        UsageRecord record = Assert.Single(_records.All);
        Assert.Equal(FunctionUsageResource.IdOf(FunctionA, 512), record.ResourceId);
        Assert.Equal(3, record.Quantity);
        Assert.Equal(60m, record.UnitPricePerHour.PerUnit);
    }

    // The 128 MiB size is gone from the catalog, but an instance of it can still be running (a version made before): it is
    // billed as the smallest size left, with its minutes, never as a missing size and never at a lower price.
    [Fact]
    public async Task AnInstanceOfTheDroppedSize128_IsBilledAs256_WithItsMinutes()
    {
        Count(FunctionA, 128, 0, 1);
        Count(FunctionA, 256, 5, 2);

        await Meter().RunTickAsync(Now, default);

        UsageRecord record = Assert.Single(_records.All);
        Assert.Equal(FunctionUsageResource.IdOf(FunctionA, 256), record.ResourceId);
        Assert.Equal(3, record.Quantity);
        Assert.Equal(39m, record.UnitPricePerHour.PerUnit);
        Assert.Equal("aaaaaaaa (256 MiB)", record.ResourceName);
    }

    [Fact]
    public async Task AFunctionWhoseRowIsGone_IsBilledStill_UnderItsId()
    {
        Count(FunctionA, 256, 0, 1);    // no name registered: the function row was deleted

        await Meter().RunTickAsync(Now, default);

        Assert.Equal("aaaaaaaa (256 MiB)", Assert.Single(_records.All).ResourceName);
    }

    [Fact]
    public async Task ASizeMissingFromTheCatalog_FailsTheWholeTick_WritingNothing_NotAZeroPrice()
    {
        _sizes.Remove(256);
        Count(FunctionA, 256, 0, 1);     // would be billed
        Count(FunctionB, 256, 0, 1);     // the size that is gone

        await Assert.ThrowsAsync<InvalidOperationException>(() => Meter().RunTickAsync(Now, default));

        Assert.Empty(_records.All);
    }

    [Fact]
    public async Task MoreMemoryThanTheLargestSize_FailsTheWholeTick_WritingNothing()
    {
        Count(FunctionA, 256, 0, 1);
        Count(FunctionB, 4096, 0, 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Meter().RunTickAsync(Now, default));

        Assert.Empty(_records.All);
    }

    [Fact]
    public async Task ATickDeletesTheSamplesOlderThanSevenDays_AndKeepsTheRest()
    {
        _usage.Readings.Add(new FunctionUsageReading(FunctionA, TenantId, 256, Now.AddDays(-8), 1));
        Count(FunctionA, 256, 0, 1);

        await Meter().RunTickAsync(Now, default);

        Assert.Equal(Now.AddDays(-7), Assert.Single(_usage.DeletedBefore));
        Assert.Single(_usage.Readings);
    }

    [Fact]
    public async Task ATickWithNoSample_StillDeletesTheOldOnes()
    {
        _usage.Readings.Add(new FunctionUsageReading(FunctionA, TenantId, 256, Now.AddDays(-8), 1));

        await Meter().RunTickAsync(Now, default);

        Assert.Empty(_usage.Readings);
    }

    [Fact]
    public async Task AOneMinuteMeter_BillsTheMinuteThatClosed()
    {
        Count(FunctionA, 256, 3, 1);                               // 09:03:30
        var tick = new DateTimeOffset(2026, 11, 30, 9, 4, 2, TimeSpan.Zero);

        await Meter(intervalMinutes: 1).RunTickAsync(tick, default);

        UsageRecord record = Assert.Single(_records.All);
        Assert.Equal(Bucket.AddMinutes(3), record.Bucket);
        Assert.Equal(1, record.IntervalMinutes);
        Assert.Equal(1, record.Quantity);
    }

    // A tick that did not run, or ran past the next boundary, leaves its bucket to the ticks after it
    // (titan-ops features/billing/metering/design.md#meters): the samples are kept, so the next tick bills it.
    [Fact]
    public async Task ABucketAnEarlierTickMissed_WithinTheHour_IsBilledByTheNextTick()
    {
        _usage.Readings.Add(new FunctionUsageReading(FunctionA, TenantId, 256, Bucket.AddMinutes(-30).AddSeconds(30), 2));   // 08:30

        int inserted = await Meter().RunTickAsync(Now, default);

        Assert.Equal(1, inserted);
        UsageRecord record = Assert.Single(_records.All);
        Assert.Equal(Bucket.AddMinutes(-30), record.Bucket);
        Assert.Equal(2, record.Quantity);
    }

    [Fact]
    public async Task EveryClosedBucketOfTheHour_IsBilled_EachInItsOwnRecord()
    {
        for (int minutesBack = 0; minutesBack < 60; minutesBack += 10)
            _usage.Readings.Add(new FunctionUsageReading(FunctionA, TenantId, 256, Bucket.AddMinutes(-minutesBack).AddSeconds(30), 1));

        int inserted = await Meter().RunTickAsync(Now, default);

        Assert.Equal(6, inserted);   // 08:10 to 09:00: the six buckets that closed in the hour before 09:10
        Assert.Equal(6, _records.All.Select(r => r.Bucket).Distinct().Count());
    }

    [Fact]
    public async Task ABucketThatBeganBeforeTheHour_IsNotBilled()
    {
        _usage.Readings.Add(new FunctionUsageReading(FunctionA, TenantId, 256, Bucket.AddMinutes(-60).AddSeconds(30), 1));   // 08:00

        int inserted = await Meter().RunTickAsync(Now, default);

        Assert.Equal(0, inserted);
        Assert.Empty(_records.All);
    }

    [Fact]
    public async Task ABucketAlreadyBilled_GetsNoSecondRecord_WhenALaterTickLooksBackOnIt()
    {
        Count(FunctionA, 256, 0, 1);
        await Meter().RunTickAsync(Now, default);
        _usage.Readings.Add(new FunctionUsageReading(FunctionA, TenantId, 256, Bucket.AddMinutes(10).AddSeconds(30), 1));

        int later = await Meter().RunTickAsync(Now.AddMinutes(10), default);

        Assert.Equal(1, later);   // only the bucket 09:10 that closed since
        Assert.Equal(2, _records.All.Count);
    }

    [Fact]
    public async Task ASizeMissingInAnEarlierBucketOfTheHour_FailsTheWholeTick_WritingNothing()
    {
        _sizes.Remove(256);
        Count(FunctionA, 256, 0, 1);
        _usage.Readings.Add(new FunctionUsageReading(FunctionB, TenantId, 256, Bucket.AddMinutes(-40).AddSeconds(30), 1));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Meter().RunTickAsync(Now, default));

        Assert.Empty(_records.All);
    }

    [Fact]
    public async Task AOneMinuteMeter_BillsEveryClosedMinuteOfTheHour()
    {
        var tick = new DateTimeOffset(2026, 11, 30, 10, 0, 2, TimeSpan.Zero);
        for (int minute = -1; minute <= 60; minute++)
            _usage.Readings.Add(new FunctionUsageReading(FunctionA, TenantId, 256, Bucket.AddMinutes(minute).AddSeconds(30), 1));

        int inserted = await Meter(intervalMinutes: 1).RunTickAsync(tick, default);

        Assert.Equal(60, inserted);   // 09:00 to 09:59; 08:59 began before the hour, 10:00 is still open
        Assert.Equal(Bucket, _records.All.Min(r => r.Bucket));
        Assert.Equal(Bucket.AddMinutes(59), _records.All.Max(r => r.Bucket));
    }

    [Fact]
    public void TheMeter_IsNamedFunction_TheNameOfItsRowInMeterTicks()
    {
        Assert.Equal("Function", Meter().Name);
    }

    private sealed class StubSizes(params FunctionSize[] seed) : IFunctionSizeRepository
    {
        private readonly List<FunctionSize> _all = seed.ToList();
        public void Remove(int memoryMiB) => _all.RemoveAll(s => s.MemoryMiB == memoryMiB);
        public Task<FunctionSize?> FindByMemoryAsync(int memoryMiB, CancellationToken ct = default) =>
            Task.FromResult(_all.FirstOrDefault(s => s.MemoryMiB == memoryMiB));
        public Task<List<FunctionSize>> ListAllAsync(CancellationToken ct = default) => Task.FromResult(_all.ToList());
        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}

// The worker's batch of instance counts (titan-ops features/ovc-function/design.md#function-billing).
public class RecordFunctionUsageCommandHandlerTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly DateTimeOffset At = new(2026, 11, 30, 9, 3, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset Arrived = new(2026, 11, 30, 9, 3, 41, TimeSpan.Zero);

    private readonly FakeFunctionUsageStore _store = new();
    private readonly FakeMeterTicks _ticks = new();

    private RecordFunctionUsageCommandHandler Handler() => new(
        _store, new FunctionClusterOptions { Clusters = [new FunctionClusterConfig { Id = "fn-dev", Name = "Function dev" }] },
        _ticks, new FakeTimeProvider(Arrived));

    // A batch is the sign the worker's count is alive, so /healthz/meters reads its row like a meter's
    // (titan-ops features/billing/metering/design.md#meter-liveness); an empty one counts too.
    [Fact]
    public async Task ABatch_EvenAnEmptyOne_IsASuccessOfTheFunctionUsageRow_AtTheTimeItArrived()
    {
        await Handler().HandleAsync(new RecordFunctionUsageCommand("fn-dev", At, []));

        Assert.Equal([("FunctionUsage", true)], _ticks.Recorded);
        Assert.Equal([Arrived], _ticks.RecordedAt);
    }

    [Fact]
    public async Task ABatchWithCounts_IsASuccessOfTheFunctionUsageRow_AfterItsSamplesAreWritten()
    {
        await Handler().HandleAsync(new RecordFunctionUsageCommand("fn-dev", At, [new FunctionUsageInstances(Guid.NewGuid(), TenantId, 128, 1)]));

        Assert.Single(_store.Readings);
        Assert.Equal([("FunctionUsage", true)], _ticks.Recorded);
    }

    [Fact]
    public async Task ABatch_WritesAnInstanceCountForEachFunctionAndMemory_AtTheTimeItWasCounted()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        await Handler().HandleAsync(new RecordFunctionUsageCommand("fn-dev", At,
            [new FunctionUsageInstances(a, TenantId, 128, 2), new FunctionUsageInstances(b, TenantId, 512, 1)]));

        Assert.Equal(2, _store.Readings.Count);
        Assert.Contains(new FunctionUsageReading(a, TenantId, 128, At, 2), _store.Readings);
        Assert.Contains(new FunctionUsageReading(b, TenantId, 512, At, 1), _store.Readings);
    }

    [Fact]
    public async Task ABatchSentAgain_WritesNothingNew()
    {
        var a = Guid.NewGuid();
        var command = new RecordFunctionUsageCommand("fn-dev", At, [new FunctionUsageInstances(a, TenantId, 128, 2)]);

        await Handler().HandleAsync(command);
        await Handler().HandleAsync(command);

        Assert.Single(_store.Readings);
    }

    [Fact]
    public async Task AFunctionAtOneMemoryTwiceInOneBatch_KeepsTheFirst()
    {
        var a = Guid.NewGuid();

        await Handler().HandleAsync(new RecordFunctionUsageCommand("fn-dev", At,
            [new FunctionUsageInstances(a, TenantId, 128, 2), new FunctionUsageInstances(a, TenantId, 128, 5)]));

        Assert.Equal(2, Assert.Single(_store.Readings).Instances);
    }

    [Fact]
    public async Task AnEmptyBatch_WritesNoSample_AndIsNotAnError()
    {
        await Handler().HandleAsync(new RecordFunctionUsageCommand("fn-dev", At, []));

        Assert.Equal(0, _store.AddCalls);
    }

    [Fact]
    public async Task ACountOfZeroInstances_IsNotStored()
    {
        await Handler().HandleAsync(new RecordFunctionUsageCommand("fn-dev", At,
            [new FunctionUsageInstances(Guid.NewGuid(), TenantId, 128, 0)]));

        Assert.Equal(0, _store.AddCalls);
    }

    [Fact]
    public async Task ACluster_ThatIsNotTheFunctionCluster_IsClusterNotFound_AndWritesNothing()
    {
        var ex = await Assert.ThrowsAsync<NotFoundException>(() => Handler().HandleAsync(new RecordFunctionUsageCommand(
            "an-incus-cluster", At, [new FunctionUsageInstances(Guid.NewGuid(), TenantId, 128, 1)])));

        Assert.Equal("CLUSTER_NOT_FOUND", ex.Code);
        Assert.Equal(0, _store.AddCalls);
        Assert.Empty(_ticks.Recorded);
    }
}
