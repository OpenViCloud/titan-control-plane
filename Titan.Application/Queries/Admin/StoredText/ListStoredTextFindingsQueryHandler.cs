using Titan.Application.Abstractions;
using Titan.Application.Queries.Admin.StoredText.Contracts;

namespace Titan.Application.Queries.Admin.StoredText;

/// The admin portal's list of findings (titan-ops architecture/background-jobs.md#stored-text-scan).
public class ListStoredTextFindingsQueryHandler(IStoredTextFindingStore findings)
{
    public const int MaxLimit = 200;

    public async Task<StoredTextFindingsQueryResult> HandleAsync(ListStoredTextFindingsQuery query, CancellationToken ct = default)
    {
        StoredTextFindingCounts counts = await findings.CountAsync(ct);
        IReadOnlyList<StoredTextFindingRow> rows = await findings.ListAsync(query.Accepted, MaxLimit, ct);
        return new StoredTextFindingsQueryResult(counts.Open, counts.Accepted, rows.ToList());
    }
}
