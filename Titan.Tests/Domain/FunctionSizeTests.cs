using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.FunctionSize;
using Titan.Domain.Aggregates.UsageRecord;
using Titan.Domain.Values;

namespace Titan.Tests.Domain;

// A function size is the key of a price (titan-ops features/ovc-function/design.md#function-billing); a record of
// function usage is the minutes of instance a size's price multiplies.
public class FunctionSizeTests
{
    [Fact]
    public void ASize_IsOneOfTheFourMemories_WithAPriceAboveZero()
    {
        var size = FunctionSize.Create(256, 39m);

        Assert.Equal(256, size.MemoryMiB);
        Assert.Equal(39m, size.PricePerHour.PerUnit);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(384)]
    [InlineData(4096)]
    public void ASize_OfAMemoryThatIsNotOneOfThem_IsRefused(int memoryMiB)
    {
        Assert.Throws<ArgumentException>(() => FunctionSize.Create(memoryMiB, 39m));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void APrice_OfZeroOrLess_IsRefused_AFunctionSizeIsNeverFree(int price)
    {
        Assert.Throws<ArgumentException>(() => FunctionSize.Create(256, price));
        FunctionSize size = FunctionSize.Create(256, 43m);
        Assert.Throws<ArgumentException>(() => size.ChangePrice(price));
        Assert.Equal(43m, size.PricePerHour.PerUnit);
    }

    [Theory]
    [InlineData(128)]    // the size dropped from the catalog
    [InlineData(384)]
    [InlineData(4096)]
    public void ASize_ThatIsNotOneOfTheFour_IsRefused(int memoryMiB)
    {
        Assert.Throws<ArgumentException>(() => FunctionSize.Create(memoryMiB, 43m));
    }

    [Fact]
    public void ChangePrice_ChangesTheRateInForce()
    {
        FunctionSize size = FunctionSize.Create(512, 60m);

        size.ChangePrice(75m);

        Assert.Equal(75m, size.PricePerHour.PerUnit);
    }
}

public class FunctionUsageRecordTests
{
    private static readonly Guid FunctionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset Bucket = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheCost_IsThePriceOfTheHourTimesTheMinutesOfInstance_Raw()
    {
        // 3 instances for 10 minutes each = 30 instance-minutes at 102 d an hour.
        UsageRecord record = UsageRecord.CreateFunction(
            FunctionId, 1024, "api", TenantId, Bucket, Bucket.AddMinutes(10), 10, 30, Rate.Of(102m), "VND");

        Assert.Equal(UsageResourceType.Function, record.ResourceType);
        Assert.Equal(30, record.Quantity);
        Assert.Equal("FUNCTION_INSTANCE", record.UsageType);
        Assert.Equal(51m, record.Cost);
        Assert.Equal(Bucket, record.Bucket);
        Assert.Equal(10, record.IntervalMinutes);
        Assert.Equal(102m, record.UnitPricePerHour.PerUnit);
    }

    [Fact]
    public void TheCost_KeepsTheRawProduct_NotAWholeDong()
    {
        // 1 instance-minute of 128 MiB at 28 d an hour = 0.4666... d, kept to the ten places of the column.
        UsageRecord record = UsageRecord.CreateFunction(
            FunctionId, 128, "api", TenantId, Bucket, Bucket.AddMinutes(1), 1, 1, Rate.Of(28m), "VND");

        Assert.Equal(0.4666666667m, record.Cost);
    }

    [Fact]
    public void TheResourceId_IsTheFunctionAndItsSize_SoTwoSizesInOneBucketAreTwoRecords()
    {
        Guid small = FunctionUsageResource.IdOf(FunctionId, 128);
        Guid large = FunctionUsageResource.IdOf(FunctionId, 256);

        Assert.NotEqual(small, large);
        Assert.Equal(small, FunctionUsageResource.IdOf(FunctionId, 128));
        Assert.NotEqual(small, FunctionUsageResource.IdOf(Guid.NewGuid(), 128));
    }

    [Fact]
    public void TheName_SaysTheSize()
    {
        UsageRecord record = UsageRecord.CreateFunction(
            FunctionId, 256, "api", TenantId, Bucket, Bucket.AddMinutes(10), 10, 5, Rate.Of(39m), "VND");

        Assert.Equal("api (256 MiB)", record.ResourceName);
        Assert.Equal(FunctionUsageResource.IdOf(FunctionId, 256), record.ResourceId);
    }

    // The name keeps to the 100 characters of the columns that hold it, whatever a function is called (a function name may be
    // 100 itself): the end of the name gives way, the size stays.
    [Theory]
    [InlineData(128)]
    [InlineData(2048)]
    public void TheName_OfAFunctionWithTheLongestName_FitsTheColumn_AndKeepsTheSize(int memoryMiB)
    {
        string longest = new('n', Function.NameMaxLength);

        UsageRecord record = UsageRecord.CreateFunction(
            FunctionId, memoryMiB, longest, TenantId, Bucket, Bucket.AddMinutes(10), 10, 5, Rate.Of(39m), "VND");

        Assert.Equal(100, record.ResourceName.Length);
        Assert.EndsWith($" ({memoryMiB} MiB)", record.ResourceName);
        Assert.StartsWith("nnnn", record.ResourceName);
    }

    [Theory]
    [InlineData(90, 128, 90)]     // room is 90 with a three-digit size: a name of exactly that is left alone
    [InlineData(91, 128, 90)]     // one over is cut
    [InlineData(89, 2048, 89)]    // room is 89 with a four-digit size
    [InlineData(90, 2048, 89)]
    [InlineData(3, 1024, 3)]      // a short name is left alone
    public void NameOf_CutsTheEndOfTheName_OnlyWhenTheWholeNameWouldPassTheColumn(int nameLength, int memoryMiB, int kept)
    {
        string name = FunctionUsageResource.NameOf(new string('n', nameLength), memoryMiB);

        Assert.Equal(new string('n', kept) + $" ({memoryMiB} MiB)", name);
        Assert.True(name.Length <= FunctionUsageResource.ResourceNameMaxLength);
    }

    [Fact]
    public void TheTokenOfTheType_RoundTrips()
    {
        Assert.Equal("FUNCTION", UsageResourceType.Function.ToDbString());
        Assert.Equal(UsageResourceType.Function, UsageResourceTypeExtensions.FromDbString("FUNCTION"));
    }
}
