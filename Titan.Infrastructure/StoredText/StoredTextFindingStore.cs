using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Titan.Application.Abstractions;
using Titan.Infrastructure.Persistence;

namespace Titan.Infrastructure.StoredText;

public sealed class StoredTextFindingStore(TitanDbContext db) : IStoredTextFindingStore
{
    private static readonly Expression<Func<StoredTextFinding, StoredTextFindingRow>> ToRow = f =>
        new StoredTextFindingRow(f.Id, f.TableName, f.ColumnName, f.RowKey, f.Kind, f.Rule, f.FirstSeenAt, f.AcceptedAt);

    public async Task<IReadOnlyList<StoredTextFindingRow>> ListAsync(bool accepted, int limit, CancellationToken ct = default) =>
        await db.StoredTextFindings.AsNoTracking()
            .Where(f => (f.AcceptedAt != null) == accepted)
            .OrderByDescending(f => f.FirstSeenAt).ThenBy(f => f.Id)
            .Take(limit).Select(ToRow).ToListAsync(ct);

    public async Task<StoredTextFindingCounts> CountAsync(CancellationToken ct = default)
    {
        int all = await db.StoredTextFindings.CountAsync(ct);
        int open = await db.StoredTextFindings.CountAsync(f => f.AcceptedAt == null, ct);
        return new StoredTextFindingCounts(open, all - open);
    }

    public async Task<StoredTextFindingRow?> StageAcceptAsync(Guid id, DateTimeOffset now, CancellationToken ct = default)
    {
        // A pass of the scan may delete the row; with the lock it is either gone here or still there at the save.
        await db.LockRowAsync($"SELECT id FROM core.stored_text_findings WHERE id = {id} FOR UPDATE", ct);
        StoredTextFinding? finding = await db.StoredTextFindings.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (finding == null)
        {
            return null;
        }
        StoredTextFindingRow before = ToRow.Compile()(finding);
        finding.AcceptedAt ??= now;
        return before;
    }
}
