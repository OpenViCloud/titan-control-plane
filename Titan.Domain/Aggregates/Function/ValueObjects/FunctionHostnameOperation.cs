using Titan.Domain.Exceptions;
using Titan.Domain.Model;

namespace Titan.Domain.Aggregates.Function;

/// What a custom hostname keeps about the operations on it (titan-ops features/ovc-function/design.md#function-custom-domain):
/// the one it waits on (its id, which the provider command carries and the report brings back, and when it was asked),
/// the last one that failed (a fixed reason, the raw detail, and when), and the state the worker read while one waits,
/// null for a hostname at rest. What the operation is, an add or a delete, is the hostname's status. Every move returns an
/// immutable object and leaves the old one as it was.
public sealed record FunctionHostnameOperation : ValueObject
{
    public Guid? PendingId { get; private init; }
    public DateTimeOffset? AskedAt { get; private init; }
    public string? FailureReason { get; private init; }
    public string? FailureDetail { get; private init; }
    public DateTimeOffset? FailedAt { get; private init; }
    public FunctionHostnameStatus? LastSeenStatus { get; private init; }

    private FunctionHostnameOperation() { }

    public static FunctionHostnameOperation None { get; } = new();

    /// An operation is asked. The last failure stays until an operation ends Done. An empty id would match no report and
    /// could never end it.
    public FunctionHostnameOperation Asked(Guid id, DateTimeOffset at, FunctionHostnameStatus? seen)
    {
        if (id == Guid.Empty)
        {
            throw new BusinessException("INVALID_REQUEST", "An operation needs an id.");
        }
        return this with { PendingId = id, AskedAt = at, LastSeenStatus = seen };
    }

    /// The reconciler read this state (null: none, the hostname was not found).
    public FunctionHostnameOperation Saw(FunctionHostnameStatus? status) => this with { LastSeenStatus = status };

    /// The operation ended Done: nothing waits, nothing is held, and the last failure is cleared.
    public FunctionHostnameOperation Done() => None;

    /// The operation gave up: nothing waits and no status is held, and the failure is recorded.
    public FunctionHostnameOperation Failed(string? reason, string? detail, DateTimeOffset at) =>
        this with
        {
            PendingId = null,
            AskedAt = null,
            LastSeenStatus = null,
            FailureReason = reason,
            FailureDetail = detail,
            FailedAt = at,
        };

    /// Nothing waits any more without an operation of its own having ended (the hostname went with its function): the
    /// last failure stays.
    public FunctionHostnameOperation ReturnedToRest() => this with { PendingId = null, AskedAt = null, LastSeenStatus = null };
}
