using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Titan.Application.Abstractions;
using Titan.Infrastructure.Hosting;
using Titan.Infrastructure.Persistence;

namespace Titan.Infrastructure.StoredText;

/// Reads every text and JSON column of the database, found in the schema, and records which rows hold text shaped like an
/// attack: the input gate judges what /v1 is sent, not what is already stored or came another way. It only reports; it mends
/// nothing (titan-ops architecture/background-jobs.md#background-jobs).
public sealed class StoredTextScan(TitanDbContext db, IJobPassLock passLock, TimeProvider clock, ILogger<StoredTextScan> logger)
    : IScheduledJob
{
    public const string JobName = "stored-text-scan";

    /// A flood of findings must not fill the pod's memory or the table, however many passes see it.
    public const int MaxFindings = 10_000;

    private const int MaxKeyLength = 200;

    public string Name => JobName;

    private sealed record Column(string Name, string Type, bool IsKey)
    {
        public bool IsText => Type != "other";
    }

    private sealed record Table(string Schema, string Name, List<Column> Columns)
    {
        // Titan's own schema goes without saying.
        public string Label => Schema == "core" ? Name : $"{Schema}.{Name}";
    }

    private sealed record Place(string Table, string Column, string RowKey);

    private sealed record Sighting(StoredTextVerdict Verdict, string ValueSha256);

    public async Task RunAsync(CancellationToken ct)
    {
        var sightings = new Dictionary<Place, Sighting>();
        List<Table> tables = await ReadSchemaAsync(ct);
        long rows = 0;
        foreach (Table table in tables)
        {
            rows += await ReadTableAsync(table, sightings, ct);
        }
        int found = sightings.Count;
        await RecordAsync(sightings, ct);
        logger.LogInformation("Stored text scan read {Rows} rows of {Tables} tables: {Findings} findings",
            rows, tables.Count, found);
    }

    private async Task<List<Table>> ReadSchemaAsync(CancellationToken ct)
    {
        // typcategory: S is every string type, A an array.
        const string sql =
            """
            SELECT n.nspname, c.relname, a.attname,
                   CASE WHEN t.typname IN ('json', 'jsonb') THEN 'json'
                        WHEN t.typcategory = 'S' THEN 'text'
                        WHEN t.typcategory = 'A' AND (e.typcategory = 'S' OR e.typname IN ('json', 'jsonb')) THEN 'array'
                        ELSE 'other' END,
                   COALESCE(a.attnum = ANY (i.indkey), false)
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_type t ON t.oid = a.atttypid
            LEFT JOIN pg_type e ON e.oid = t.typelem
            LEFT JOIN pg_index i ON i.indrelid = c.oid AND i.indisprimary
            WHERE c.relkind IN ('r', 'p') AND NOT c.relispartition AND a.attnum > 0 AND NOT a.attisdropped
              AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
            ORDER BY 1, 2, a.attnum
            """;
        var tables = new List<Table>();
        await ReadOnlyAsync(sql, reader =>
        {
            string schema = reader.GetString(0);
            string name = reader.GetString(1);
            if (tables.Count == 0 || tables[^1].Schema != schema || tables[^1].Name != name)
            {
                tables.Add(new Table(schema, name, []));
            }
            tables[^1].Columns.Add(new Column(reader.GetString(2), reader.GetString(3), reader.GetBoolean(4)));
        }, ct);
        return tables.Where(t => t.Columns.Any(c => c.IsText)).ToList();
    }

    private async Task<long> ReadTableAsync(Table table, Dictionary<Place, Sighting> sightings, CancellationToken ct)
    {
        List<Column> keys = table.Columns.Where(c => c.IsKey).ToList();
        List<Column> texts = table.Columns.Where(c => c.IsText).ToList();
        // A table without a key names its rows by their place in it.
        string rowKey = keys.Count == 0 ? "ctid::text" : $"concat_ws('/', {string.Join(", ", keys.Select(k => Quote(k.Name) + "::text"))})";
        string values = string.Join(", ", texts.Select(c => c.Type == "array" ? $"to_jsonb({Quote(c.Name)})::text" : $"{Quote(c.Name)}::text"));
        string sql = $"SELECT {rowKey}, {values} FROM {Quote(table.Schema)}.{Quote(table.Name)}";

        long rows = 0;
        await ReadOnlyAsync(sql, reader =>
        {
            rows++;
            for (int i = 0; i < texts.Count; i++)
            {
                if (sightings.Count >= MaxFindings || reader.IsDBNull(i + 1))
                {
                    continue;
                }
                string value = reader.GetString(i + 1);
                StoredTextVerdict? verdict = StoredTextRules.Judge(table.Label, texts[i].Name, value, isJson: texts[i].Type != "text");
                if (verdict != null)
                {
                    sightings[new Place(table.Label, texts[i].Name, NameOfRow(reader.GetString(0)))] = new Sighting(verdict, Sha256(value));
                }
            }
        }, ct);
        return rows;
    }

    // A SELECT in a read-only transaction of its own: a pass holds no snapshot longer than one table takes, and reads a table
    // row by row whatever its size.
    private async Task ReadOnlyAsync(string sql, Action<DbDataReader> read, CancellationToken ct)
    {
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(ct);
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandTimeout = 300;
        command.CommandText = "SET TRANSACTION READ ONLY";
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = sql;
        await using (DbDataReader reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                read(reader);
            }
        }
        await transaction.CommitAsync(ct);
    }

    private async Task RecordAsync(Dictionary<Place, Sighting> sightings, CancellationToken ct)
    {
        // After the reads, unlike the other passes: the lock lives in one transaction and the reads take one per table. Of two
        // passes at once the later save may rest on the older reads; the next pass puts that right.
        await passLock.TakeAsync(JobName, ct);
        DateTimeOffset now = clock.GetUtcNow();
        List<StoredTextFinding> known = await db.StoredTextFindings.ToListAsync(ct);
        // At the ceiling the pass stopped looking, so what it did not see may still be there.
        bool sawEverything = sightings.Count < MaxFindings;
        int kept = 0;
        var changed = new HashSet<Place>();
        foreach (StoredTextFinding finding in known)
        {
            var place = new Place(finding.TableName, finding.ColumnName, finding.RowKey);
            bool isSeen = sightings.TryGetValue(place, out Sighting? sighting);
            // A value that changed is a new finding with a new id: accepting the old id must not accept what nobody has read.
            bool hasChanged = isSeen && finding.ValueSha256 != sighting!.ValueSha256;
            if (hasChanged || (!isSeen && sawEverything))
            {
                if (hasChanged)
                {
                    changed.Add(place);
                }
                db.StoredTextFindings.Remove(finding);
                continue;
            }
            kept++;
            if (isSeen)
            {
                finding.Kind = sighting!.Verdict.Kind;
                finding.Rule = sighting.Verdict.Rule;
                sightings.Remove(place);
            }
        }
        var opened = new List<StoredTextFinding>();
        // The changed ones first: at the ceiling they must not lose the place they had.
        foreach (var (place, sighting) in sightings.OrderByDescending(s => changed.Contains(s.Key)).Take(Math.Max(0, MaxFindings - kept)))
        {
            var finding = new StoredTextFinding
            {
                Id = Guid.NewGuid(),
                TableName = place.Table,
                ColumnName = place.Column,
                RowKey = place.RowKey,
                Kind = sighting.Verdict.Kind,
                Rule = sighting.Verdict.Rule,
                ValueSha256 = sighting.ValueSha256,
                FirstSeenAt = now,
            };
            db.StoredTextFindings.Add(finding);
            opened.Add(finding);
        }
        await db.SaveChangesAsync(ct);
        foreach (StoredTextFinding finding in opened)
        {
            logger.LogWarning("Stored text finding {FindingId}: {Table}.{Column} of row {RowKey} looks like {Kind}",
                finding.Id, finding.TableName, finding.ColumnName, finding.RowKey, finding.Kind);
        }
    }

    // A text key may itself be the payload, and a finding goes to a log and an alert.
    private static string NameOfRow(string key) =>
        key.Length <= MaxKeyLength && StoredTextRules.IsPlain(key) ? key : "sha256:" + Sha256(key);

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // The names come from the catalog, not from a request; quoting keeps any name one identifier.
    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
