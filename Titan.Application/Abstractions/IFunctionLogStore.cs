namespace Titan.Application.Abstractions;

/// The function cluster's log store (titan-ops features/ovc-function/design.md#function-logs): what the functions printed,
/// and the lines Titan writes beside them, kept seven days.
public interface IFunctionLogStore
{
    /// The newest lines of one function of one tenant since a time, newest first, at most limit.
    Task<IReadOnlyList<FunctionLogLine>> ReadAsync(Guid tenantId, Guid functionId, DateTimeOffset since, int limit,
        CancellationToken ct = default);
}

/// One line: when, the version that printed it (null for a line of none), stdout, stderr or titan, and the text.
public sealed record FunctionLogLine(DateTimeOffset Time, Guid? VersionId, string Stream, string Message);

/// A named failure of the log store. The message is written by the adapter: it never carries a credential.
public class FunctionLogStoreException(string message) : Exception(message);
