using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Titan.Infrastructure.Migrations;

namespace Titan.Tests.Infrastructure;

// The 128 MiB size leaves the catalog: its row goes, the other four stay as they are, and Down puts it back at the price it
// had (titan-ops features/catalog/design.md#function-sizes).
public class FunctionDropsSize128MigrationTests
{
    [Fact]
    public void Up_DeletesTheRowOf128_AndNothingElse()
    {
        var up = new FunctionDropsSize128().UpOperations;

        MigrationOperation only = Assert.Single(up);
        DeleteDataOperation deleted = Assert.IsType<DeleteDataOperation>(only);
        Assert.Equal(("core", "function_sizes"), (deleted.Schema, deleted.Table));
        Assert.Equal(["memory_mib"], deleted.KeyColumns);
        Assert.Equal(128, deleted.KeyValues[0, 0]);
    }

    [Fact]
    public void Down_PutsTheRowOf128_BackAtTwentyOneDongAnHour()
    {
        var down = new FunctionDropsSize128().DownOperations;

        MigrationOperation only = Assert.Single(down);
        InsertDataOperation inserted = Assert.IsType<InsertDataOperation>(only);
        Assert.Equal(("core", "function_sizes"), (inserted.Schema, inserted.Table));
        Assert.Equal(["memory_mib", "price_per_hour"], inserted.Columns);
        Assert.Equal(128, inserted.Values[0, 0]);
        Assert.Equal(21m, inserted.Values[0, 1]);
    }
}
