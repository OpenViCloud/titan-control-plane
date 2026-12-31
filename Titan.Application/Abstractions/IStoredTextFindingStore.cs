namespace Titan.Application.Abstractions;

/// The findings of the stored text scan (titan-ops architecture/background-jobs.md#stored-text-scan), as a platform admin
/// may see them: where a value is and which rule it breaks. The value is the customer's, so it is not here,
/// nor is its hash, unless the value is itself the row's key and the key is shown as a hash.
public interface IStoredTextFindingStore
{
    /// Newest first, at most limit.
    Task<IReadOnlyList<StoredTextFindingRow>> ListAsync(bool accepted, int limit, CancellationToken ct = default);

    Task<StoredTextFindingCounts> CountAsync(CancellationToken ct = default);

    /// Locks the finding and stages its acceptance; the caller saves. Returns the finding as it was before,
    /// so one that was already accepted says so, or null when there is none.
    Task<StoredTextFindingRow?> StageAcceptAsync(Guid id, DateTimeOffset now, CancellationToken ct = default);
}

/// Rule is null on a finding recorded before rules were kept, until a pass of the scan finds it again.
public record StoredTextFindingRow(
    Guid Id, string Table, string Column, string RowKey, string Kind, string? Rule,
    DateTimeOffset FirstSeenAt, DateTimeOffset? AcceptedAt);

public record StoredTextFindingCounts(int Open, int Accepted);
