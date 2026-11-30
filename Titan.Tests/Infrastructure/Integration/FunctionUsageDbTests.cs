using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Titan.Application.Abstractions;
using Titan.Application.Options;
using Titan.Application.Services.Billing.Metering;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.UsageRecord;
using Titan.Infrastructure.Persistence;
using Titan.Infrastructure.Repositories;

namespace Titan.Tests.Infrastructure.Integration;

/// The function usage table and the function meter on Postgres (titan-ops features/ovc-function/design.md#function-billing): the
/// insert that skips a row already stored, the sum over a window with the function's name, the DELETE of old samples, the
/// raw-SQL insert of the usage record under its FUNCTION token, and the meter that joins them. InMemory runs none of the SQL.
/// Category=Integration — its own CI step; needs real Postgres.
[Trait("Category", "Integration")]
[Collection(PostgresCollection.Name)]
public class FunctionUsageDbTests(PostgresFixture pg)
{
    private static readonly DateTimeOffset Bucket = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    private static FunctionUsageReading Reading(Guid functionId, Guid tenantId, int memoryMiB, DateTimeOffset at, int instances) =>
        new(functionId, tenantId, memoryMiB, at, instances);

    [Fact]
    public async Task ABatchSentAgain_WritesNothingNew_AndTheOffsetIsZero()
    {
        Guid functionId = Guid.NewGuid();
        Guid tenantId = Guid.NewGuid();
        DateTimeOffset at = new DateTimeOffset(2026, 11, 30, 16, 1, 0, TimeSpan.FromHours(7));    // 09:01Z

        await using (TitanDbContext db = pg.NewDbContext())
        {
            var store = new FunctionUsageStore(db);
            await store.AddAsync([Reading(functionId, tenantId, 128, at, 2)]);
            await store.AddAsync([Reading(functionId, tenantId, 128, at, 9)]);
        }

        await using TitanDbContext read = pg.NewDbContext();
        FunctionUsageSample row = Assert.Single(await read.FunctionUsageSamples.Where(s => s.FunctionId == functionId).ToListAsync());
        Assert.Equal(2, row.Instances);
        Assert.Equal(at, row.SampledAt);
        Assert.Equal(TimeSpan.Zero, row.SampledAt.Offset);
        Assert.Equal(tenantId, row.TenantId);
    }

    [Fact]
    public async Task TheSum_OfAWindow_IsPerFunctionAndMemory_HalfOpen_AndNamesTheFunctionWhileItsRowIsThere()
    {
        Function function = Function.Create(Guid.NewGuid(), "fn-db", "summed");
        Guid gone = Guid.NewGuid();
        Guid tenantId = function.TenantId;
        await using (TitanDbContext db = pg.NewDbContext())
        {
            db.Functions.Add(function);
            await db.SaveChangesAsync();
            var store = new FunctionUsageStore(db);
            await store.AddAsync(
            [
                Reading(function.Id, tenantId, 128, Bucket, 1),                      // the window's first instant: in
                Reading(function.Id, tenantId, 128, Bucket.AddMinutes(1), 2),
                Reading(function.Id, tenantId, 256, Bucket.AddMinutes(2), 1),
                Reading(function.Id, tenantId, 128, Bucket.AddMinutes(10), 5),       // the window's end: out
                Reading(function.Id, tenantId, 128, Bucket.AddMinutes(-1), 7),       // before it: out
                Reading(gone, tenantId, 512, Bucket.AddMinutes(3), 1),               // a function whose row is not there
            ]);
        }

        await using TitanDbContext read = pg.NewDbContext();
        List<FunctionUsageSum> sums = await new FunctionUsageStore(read).SumAsync(Bucket, Bucket.AddMinutes(10));

        var mine = sums.Where(s => s.FunctionId == function.Id).OrderBy(s => s.MemoryMiB).ToList();
        Assert.Equal([(128, 3, "summed"), (256, 1, "summed")], mine.Select(s => (s.MemoryMiB, s.InstanceMinutes, s.FunctionName)));
        FunctionUsageSum orphan = Assert.Single(sums, s => s.FunctionId == gone);
        Assert.Null(orphan.FunctionName);
        Assert.Equal(1, orphan.InstanceMinutes);
    }

    [Fact]
    public async Task TheDelete_RemovesTheSamplesBeforeTheCutoff_AndOnlyThose()
    {
        Guid functionId = Guid.NewGuid();
        DateTimeOffset cutoff = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);
        await using (TitanDbContext db = pg.NewDbContext())
        {
            await new FunctionUsageStore(db).AddAsync(
            [
                Reading(functionId, Guid.NewGuid(), 128, cutoff.AddSeconds(-60), 1),
                Reading(functionId, Guid.NewGuid(), 128, cutoff, 1),
            ]);
        }

        await using (TitanDbContext db = pg.NewDbContext())
        {
            Assert.True(await new FunctionUsageStore(db).DeleteSampledBeforeAsync(cutoff) >= 1);
        }

        await using TitanDbContext read = pg.NewDbContext();
        FunctionUsageSample kept = Assert.Single(await read.FunctionUsageSamples.Where(s => s.FunctionId == functionId).ToListAsync());
        Assert.Equal(cutoff, kept.SampledAt);
    }

    [Fact]
    public async Task TheMeter_BillsAClosedBucketFromRealSamples_AsAFunctionRecord_ThroughRawSql_AndASecondTickIsANoOp()
    {
        Function function = Function.Create(Guid.NewGuid(), "fn-db", "metered");
        DateTimeOffset tick = new(2099, 1, 1, 9, 10, 4, TimeSpan.Zero);        // a bucket no other test fills
        DateTimeOffset bucket = new(2099, 1, 1, 9, 0, 0, TimeSpan.Zero);
        await using (TitanDbContext db = pg.NewDbContext())
        {
            db.Functions.Add(function);
            await db.SaveChangesAsync();
            await new FunctionUsageStore(db).AddAsync(
            [
                Reading(function.Id, function.TenantId, 1024, bucket.AddMinutes(1), 2),
                Reading(function.Id, function.TenantId, 1024, bucket.AddMinutes(2), 1),
            ]);
        }

        async Task<int> TickAsync()
        {
            await using TitanDbContext db = pg.NewDbContext();
            var meter = new FunctionMeterService(new FunctionUsageStore(db), new FunctionSizeRepository(db),
                new UsageRecordRepository(db), Options.Create(new BillingMeterOptions { IntervalMinutes = 10 }));
            return await meter.RunTickAsync(tick, default);
        }

        Assert.Equal(1, await TickAsync());
        Assert.Equal(0, await TickAsync());

        await using TitanDbContext read = pg.NewDbContext();
        UsageRecord record = Assert.Single(await read.UsageRecords.Where(r => r.TenantId == function.TenantId).ToListAsync());
        Assert.Equal(UsageResourceType.Function, record.ResourceType);
        Assert.Equal(bucket, record.Bucket);
        Assert.Equal(3, record.Quantity);
        Assert.Equal(102m, record.UnitPricePerHour.PerUnit);       // the migration's seed row of the 1024 MiB size
        Assert.Equal(5.1m, record.Cost);                            // 102 d an hour x 3 / 60
        Assert.Equal("metered (1024 MiB)", record.ResourceName);
        Assert.Equal(FunctionUsageResource.IdOf(function.Id, 1024), record.ResourceId);
        // The token in the column is the one the raw insert wrote, not the member name.
        Assert.Equal(1, await read.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM core.usage_records WHERE tenant_id = {function.TenantId} AND resource_type = 'FUNCTION'").SingleAsync());
    }
}
