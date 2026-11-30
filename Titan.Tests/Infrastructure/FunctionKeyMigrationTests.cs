using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Titan.Infrastructure.Migrations;

namespace Titan.Tests.Infrastructure;

// A function, a version and a runtime that exist before FunctionKey read as having no key and no key check: the columns are
// NOT NULL with defaults, or the migration fails on a table with rows (titan-ops features/ovc-function/design.md#function-url).
public class FunctionKeyMigrationTests
{
    private static AddColumnOperation Added(string table, string column) =>
        new FunctionKey().UpOperations.OfType<AddColumnOperation>().Single(op => op.Table == table && op.Name == column);

    [Theory]
    [InlineData("functions", "key_generation")]
    [InlineData("functions", "key_generation_asked")]
    public void AFunctionBeforeTheMigration_HasNeverHadAKey(string table, string column)
    {
        AddColumnOperation added = Added(table, column);

        Assert.Equal(("integer", false, 0), (added.ColumnType, added.IsNullable, added.DefaultValue));
    }

    [Theory]
    [InlineData("function_versions", "runtime_checks_key")]
    [InlineData("function_runtimes", "checks_key")]
    public void AVersionAndARuntimeBeforeTheMigration_DoNotCheckAKey(string table, string column)
    {
        AddColumnOperation added = Added(table, column);

        Assert.Equal(("boolean", false, false), (added.ColumnType, added.IsNullable, added.DefaultValue));
    }

    [Theory]
    [InlineData("key_sha256")]
    [InlineData("deploying_key_generation")]
    [InlineData("deploying_key_sha256")]
    public void TheKeyAndTheWaitingChange_AreNullBeforeTheMigration(string column)
    {
        Assert.True(Added("functions", column).IsNullable);
    }

    [Fact]
    public void OnlyPythonAndNodejs_AreMarkedAsCheckingAKey_AndGoStaysFalse()
    {
        var updates = new FunctionKey().UpOperations.OfType<UpdateDataOperation>().ToList();

        Assert.Equal(3, updates.Count);
        Assert.Equal(["True", "True", "False"], updates.Select(u => u.Columns.Zip(Enumerable.Range(0, u.Columns.Length))
            .Where(c => c.First == "checks_key").Select(c => u.Values[0, c.Second]!.ToString()!).Single()));
    }
}
