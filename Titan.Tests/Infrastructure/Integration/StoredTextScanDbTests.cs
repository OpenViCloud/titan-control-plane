using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Admin.StoredText;
using Titan.Application.Commands.Admin.StoredText.Contracts;
using Titan.Domain.Aggregates.AdminAuditLog;
using Titan.Infrastructure.Persistence;
using Titan.Infrastructure.Repositories;
using Titan.Infrastructure.StoredText;

namespace Titan.Tests.Infrastructure.Integration;

/// The scan reads the schema and every row with SQL of its own, so it is measured on Postgres
/// (titan-ops architecture/background-jobs.md#background-jobs). Rows are written as an intruder would: straight into tables.
/// The collection's database is shared, so each test looks at its own rows. Category=Integration.
[Trait("Category", "Integration")]
[Collection(PostgresCollection.Name)]
public class StoredTextScanDbTests(PostgresFixture pg) : IAsyncLifetime
{
    private const string Payload = "x'); DROP TABLE core.vms;--";
    private readonly RecordingLogger _logger = new();

    public async Task InitializeAsync() =>
        await ExecuteAsync("CREATE TABLE IF NOT EXISTS core.scan_probe (id text PRIMARY KEY, note text, doc jsonb, tags text[], at timestamptz)");

    // The table is not the migrations': the guards that compare the model with the database must not see it.
    public async Task DisposeAsync() => await ExecuteAsync("DROP TABLE core.scan_probe");

    private async Task ExecuteAsync(string sql, params object[] args)
    {
        await using TitanDbContext db = pg.NewDbContext();
        await db.Database.ExecuteSqlRawAsync(sql, args);
    }

    private async Task ScanAsync()
    {
        await using TitanDbContext db = pg.NewDbContext();
        await new StoredTextScan(db, new PostgresJobPassLock(db), TimeProvider.System, _logger).RunAsync(CancellationToken.None);
    }

    private async Task<List<StoredTextFinding>> FindingsAsync(string? table = "scan_probe")
    {
        await using TitanDbContext db = pg.NewDbContext();
        return await db.StoredTextFindings.AsNoTracking().Where(f => f.TableName == table).OrderBy(f => f.ColumnName).ToListAsync();
    }

    [Fact]
    public async Task APayloadInAnyTextColumn_IsFound_AndItsTextIsKeptNowhere()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe VALUES ({0}, {1}, {2}::jsonb, ARRAY[{1}], now())",
            "row-1", Payload, "{\"a\":\"\\u003cscript>\"}");

        await ScanAsync();

        List<StoredTextFinding> found = await FindingsAsync();
        Assert.Equal([("doc", "html"), ("note", "sql"), ("tags", "sql")], found.Select(f => (f.ColumnName, f.Kind)));
        Assert.Equal(["html-tag", "sql-after-quote", "sql-after-quote"], found.Select(f => f.Rule));
        Assert.All(found, f => Assert.Equal("row-1", f.RowKey));
        Assert.All(found, f => Assert.DoesNotContain("DROP", string.Join("|", f.RowKey, f.Kind, f.ValueSha256)));
        Assert.NotEmpty(_logger.Lines);
        Assert.DoesNotContain(_logger.Lines, line => line.Contains("DROP TABLE") || line.Contains("<script"));
    }

    [Fact]
    public async Task AKeyThatIsAPayload_IsNamedByItsHash()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id) VALUES ({0})", Payload);

        await ScanAsync();

        StoredTextFinding found = Assert.Single(await FindingsAsync());
        Assert.Equal("id", found.ColumnName);
        Assert.Matches("^sha256:[0-9a-f]{64}$", found.RowKey);
    }

    [Fact]
    public async Task AnAcceptedFinding_StaysAccepted_UntilItsValueChanges()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('row-1', {0})", Payload);
        await ScanAsync();
        await ExecuteAsync("UPDATE core.stored_text_findings SET accepted_at = now() WHERE table_name = 'scan_probe'");

        await ScanAsync();
        StoredTextFinding same = Assert.Single(await FindingsAsync());
        Assert.NotNull(same.AcceptedAt);

        await ExecuteAsync("UPDATE core.scan_probe SET note = {0}", Payload + " again");
        await ScanAsync();
        StoredTextFinding changed = Assert.Single(await FindingsAsync());
        Assert.Null(changed.AcceptedAt);
        // An operator who read the value before accepts by an id that no longer exists, not the value nobody has read.
        Assert.NotEqual(same.Id, changed.Id);
        Assert.True(changed.FirstSeenAt > same.FirstSeenAt);
    }

    [Fact]
    public async Task ARowThatIsMended_LosesItsFinding()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('row-1', {0}), ('row-2', {0})", Payload);
        await ScanAsync();
        Assert.Equal(2, (await FindingsAsync()).Count);

        await ExecuteAsync("UPDATE core.scan_probe SET note = 'mended' WHERE id = 'row-1'");
        await ExecuteAsync("DELETE FROM core.scan_probe WHERE id = 'row-2'");
        await ScanAsync();

        Assert.Empty(await FindingsAsync());
    }

    [Fact]
    public async Task ThePass_ChangesNoRowItReads()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('row-1', {0})", Payload);
        string before = await VersionAsync();

        await ScanAsync();

        Assert.Equal(before, await VersionAsync());

        async Task<string> VersionAsync()
        {
            await using TitanDbContext db = pg.NewDbContext();
            return await db.Database.SqlQuery<string>(
                $"SELECT xmin::text || ctid::text || note AS \"Value\" FROM core.scan_probe").SingleAsync();
        }
    }

    // A cast can run code of the database's own, which is how this read tries to write.
    [Fact]
    public async Task ARead_ThatWouldWrite_IsRefusedByTheDatabase()
    {
        await ExecuteAsync(
            """
            CREATE TYPE core.scan_key AS ENUM ('a');
            CREATE TABLE core.scan_writes (at timestamptz);
            CREATE FUNCTION core.scan_key_text(core.scan_key) RETURNS text LANGUAGE plpgsql AS
                $f$ BEGIN INSERT INTO core.scan_writes VALUES (now()); RETURN 'a'; END $f$;
            CREATE CAST (core.scan_key AS text) WITH FUNCTION core.scan_key_text(core.scan_key);
            CREATE TABLE core.scan_keyed (id core.scan_key PRIMARY KEY, note text);
            INSERT INTO core.scan_keyed VALUES ('a', 'b');
            """);
        try
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(ScanAsync);

            Assert.Equal(PostgresErrorCodes.ReadOnlySqlTransaction, refused.SqlState);
        }
        finally
        {
            await ExecuteAsync("DROP TABLE core.scan_keyed, core.scan_writes; DROP TYPE core.scan_key CASCADE");
        }
    }

    [Fact]
    public async Task AFindingOlderThanItsRule_IsGivenOneByTheNextPass_AndStaysAccepted()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('row-1', {0})", Payload);
        await ScanAsync();
        await ExecuteAsync("UPDATE core.stored_text_findings SET rule = NULL, accepted_at = now() WHERE table_name = 'scan_probe'");

        await ScanAsync();

        StoredTextFinding found = Assert.Single(await FindingsAsync());
        Assert.Equal("sql-after-quote", found.Rule);
        Assert.NotNull(found.AcceptedAt);
    }

    [Fact]
    public async Task AnAdminsAcceptance_IsSavedWithItsAuditRow_AndMovesTheFindingToTheOtherList()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('row-1', {0})", Payload);
        await ScanAsync();
        Guid id = Assert.Single(await FindingsAsync()).Id;

        await using (TitanDbContext db = pg.NewDbContext())
        {
            await new AcceptStoredTextFindingCommandHandler(
                new StoredTextFindingStore(db), new AdminAuditLogRepository(db), Callers.Admin("admin-1"),
                TimeProvider.System, NullLogger<AcceptStoredTextFindingCommandHandler>.Instance)
                .HandleAsync(new AcceptStoredTextFindingCommand(id));
        }

        await using TitanDbContext read = pg.NewDbContext();
        var store = new StoredTextFindingStore(read);
        Assert.DoesNotContain(await store.ListAsync(accepted: false, 200), f => f.Id == id);
        Assert.NotNull(Assert.Single(await store.ListAsync(accepted: true, 200), f => f.Id == id).AcceptedAt);
        AdminAuditLog entry = Assert.Single(await read.AdminAuditLogs.Where(a => a.ResourceKey == id.ToString()).ToListAsync());
        Assert.Equal(("admin-1", "scan_probe.note row=row-1 rule=sql-after-quote"), (entry.ActorKeycloakUserId, entry.Detail));
    }

    [Fact]
    public async Task TheList_IsNewestFirst_StopsAtTheLimit_AndTheCountsAreOfAll()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('old', {0}), ('mid', {0}), ('new', {0}), ('done', {0})", Payload);
        await ScanAsync();
        await ExecuteAsync(
            "UPDATE core.stored_text_findings SET first_seen_at = CASE row_key WHEN 'old' THEN now() + interval '1 day' "
            + "WHEN 'mid' THEN now() + interval '2 days' ELSE now() + interval '3 days' END, "
            + "accepted_at = CASE row_key WHEN 'done' THEN now() END WHERE table_name = 'scan_probe'");

        await using TitanDbContext db = pg.NewDbContext();
        var store = new StoredTextFindingStore(db);
        IReadOnlyList<StoredTextFindingRow> newest = await store.ListAsync(accepted: false, 2);
        StoredTextFindingCounts counts = await store.CountAsync();

        Assert.Equal(["new", "mid"], newest.Select(f => f.RowKey));
        Assert.Equal(await db.StoredTextFindings.CountAsync(f => f.AcceptedAt == null), counts.Open);
        Assert.Equal(await db.StoredTextFindings.CountAsync(f => f.AcceptedAt != null), counts.Accepted);
        Assert.True(counts is { Open: >= 3, Accepted: >= 1 }, counts.ToString());
    }

    // What the migrations seed (sizes, offerings, templates) is Titan's own text.
    [Fact]
    public async Task WhatTheMigrationsSeed_IsNotSuspicious()
    {
        await ScanAsync();

        foreach (string table in new[] { "vm_offerings", "volume_offerings", "snapshot_offerings", "vm_templates", "function_runtimes", "meter_ticks", "stored_text_findings", "public.__EFMigrationsHistory" })
        {
            Assert.Empty(await FindingsAsync(table));
        }
    }

    // An exception for a column that was renamed would leave the new name to the strict rule, and the old one unread.
    [Fact]
    public async Task EveryDeclaredColumn_IsInTheSchema()
    {
        await using TitanDbContext db = pg.NewDbContext();
        List<string> columns = await db.Database.SqlQuery<string>(
            $"SELECT table_name || '.' || column_name AS \"Value\" FROM information_schema.columns WHERE table_schema = 'core'").ToListAsync();

        Assert.True(columns.Count > 300, $"only {columns.Count} columns read");
        Assert.Empty(StoredTextRules.DeclaredColumns.Except(columns));
    }

    // Past the ceiling a pass has not looked everywhere, so a finding it did not reach is not taken for mended.
    [Fact]
    public async Task AFlood_StopsAtTheCeiling_AndForgetsNoFinding()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('gone', {0}), ('changed', {0})", Payload);
        await ScanAsync();
        await ExecuteAsync("DELETE FROM core.scan_probe");
        const string flood = "INSERT INTO core.scan_probe (id, note) SELECT 'row-' || i, {0} FROM generate_series({1}, {2}) i";
        await ExecuteAsync(flood, Payload, 1, StoredTextScan.MaxFindings - 1);
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('changed', {0})", Payload + " again");
        await ExecuteAsync(flood, Payload, StoredTextScan.MaxFindings, StoredTextScan.MaxFindings + 1);

        await ScanAsync();

        await using TitanDbContext db = pg.NewDbContext();
        Assert.Equal(StoredTextScan.MaxFindings, await db.StoredTextFindings.CountAsync());
        List<string> rows = (await FindingsAsync()).Select(f => f.RowKey).ToList();
        Assert.Contains("gone", rows);
        Assert.Contains("changed", rows);
    }

    [Fact]
    public async Task PassesAtOnce_AllEnd_WithOneFinding()
    {
        await ExecuteAsync("INSERT INTO core.scan_probe (id, note) VALUES ('row-1', {0})", Payload);

        await Task.WhenAll(ScanAsync(), ScanAsync(), ScanAsync());

        Assert.Single(await FindingsAsync());
    }

    private sealed class RecordingLogger : ILogger<StoredTextScan>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
        {
            lock (Lines)
            {
                Lines.Add(format(state, e));
            }
        }
    }
}
