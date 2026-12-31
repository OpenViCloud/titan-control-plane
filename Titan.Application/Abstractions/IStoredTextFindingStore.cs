namespace Titan.Application.Abstractions;

/// The findings of the stored text scan (titan-ops architecture/background-jobs.md#stored-text-scan), as a platform admin
/// may see them: where a value is and which rule it breaks. The value is the customer's, so neither it nor its hash is here.
public interface IStoredTextFindingStore
{
    /// Newest first, at most limit.
    Task<IReadOnlyList<StoredTextFindingRow>> ListAsync(bool accepted, int limit, CancellationToken ct = default);

    Task<StoredTextFindingCounts> CountAsync(CancellationToken ct = default);

    /// Locks the finding and stages its acceptance; the caller's save writes both. Returns the finding as it was before,
    /// so one that was already accepted says so, or null when there is none.
    Task<StoredTextFindingRow?> StageAcceptAsync(Guid id, DateTimeOffset now, CancellationToken ct = default);
}

/// Rule is null on a finding recorded before rules were kept, until the next pass of the scan.
public record StoredTextFindingRow(
    Guid Id, string Table, string Column, string RowKey, string Kind, string? Rule,
    DateTimeOffset FirstSeenAt, DateTimeOffset? AcceptedAt);

public record StoredTextFindingCounts(int Open, int Accepted);
