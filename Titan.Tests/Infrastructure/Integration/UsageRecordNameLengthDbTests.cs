using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.UsageRecord;
using Titan.Domain.Aggregates.Volume;
using Titan.Domain.Values;
using Titan.Infrastructure.Persistence;
using Titan.Infrastructure.Repositories;

namespace Titan.Tests.Infrastructure.Integration;

/// A usage record keeps the name the resource had when it was metered, and a volume or snapshot name may be
/// Volume.NameMaxLength characters long: it is stored whole, or the insert fails and the meter's run stops at that row
/// (titan-ops features/billing/metering/design.md#meters). Category=Integration — needs real Postgres: InMemory has no
/// column length.
[Trait("Category", "Integration")]
[Collection(PostgresCollection.Name)]
public class UsageRecordNameLengthDbTests(PostgresFixture pg)
{
    [Fact]
    public async Task AVolumeNamedToTheLimit_IsStored_WithItsWholeName()
    {
        string name = new('v', Volume.NameMaxLength);
        UsageRecord record = UsageRecord.CreateDisk(Guid.NewGuid(), name, Guid.NewGuid(), DateTimeOffset.UtcNow, 10,
            20, Rate.Of(1m), "VND");

        await using (TitanDbContext db = pg.NewDbContext())
        {
            Assert.True(await new UsageRecordRepository(db).TryInsertAsync(record, CancellationToken.None));
        }

        await using TitanDbContext read = pg.NewDbContext();
        Assert.Equal(name, read.UsageRecords.Single(r => r.Id == record.Id).ResourceName);
    }

    // A function's record names it with its size, so a name of the longest length is cut to fit: the insert takes it, and the
    // end of the name is what is lost, never the size.
    [Fact]
    public async Task AFunctionNamedToTheLimit_IsStored_CutToTheColumn_WithItsSize()
    {
        string name = new('f', Function.NameMaxLength);
        UsageRecord record = UsageRecord.CreateFunction(Guid.NewGuid(), 2048, name, Guid.NewGuid(), DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, 10, 3, Rate.Of(187m), "VND");

        await using (TitanDbContext db = pg.NewDbContext())
        {
            Assert.True(await new UsageRecordRepository(db).TryInsertAsync(record, CancellationToken.None));
        }

        await using TitanDbContext read = pg.NewDbContext();
        string stored = read.UsageRecords.Single(r => r.Id == record.Id).ResourceName;
        Assert.Equal(100, stored.Length);
        Assert.EndsWith(" (2048 MiB)", stored);
    }
}
