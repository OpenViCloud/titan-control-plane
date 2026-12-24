using Titan.Domain.Exceptions;

namespace Titan.Domain.Aggregates.Function;

public partial class FunctionHostname
{
    /// Called by Function.AddHostname after the function checked itself, with the id the handler chose.
    internal static FunctionHostname Create(Guid id, Guid functionId, Guid tenantId, CustomHostname hostname)
    {
        if (id == Guid.Empty)
        {
            throw new BusinessException("INVALID_REQUEST", "A hostname needs an id.");
        }
        var created = new FunctionHostname
        {
            Id = id,
            FunctionId = functionId,
            TenantId = tenantId,
            Hostname = hostname,
            Status = FunctionHostnameStatus.Creating,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        created.Operation = created.Operation.Asked(Guid.NewGuid(), DateTimeOffset.UtcNow, null);
        return created;
    }

    /// The add this hostname waits on, for its command.
    internal Guid PendingAdd()
    {
        if (Status != FunctionHostnameStatus.Creating || Operation.PendingId == null)
        {
            throw new BusinessException("INVALID_STATUS", "No add is waiting for this hostname.");
        }
        return Operation.PendingId.Value;
    }

    /// The add command ended Done: the hostname rests in the state the worker read, Unknown when it read none. Ignored,
    /// returning false, when it names another operation than the add the hostname waits on.
    internal bool CreateSucceeded(Guid operationId, FunctionHostnameStatus? status)
    {
        if (!IsWaitingOn(operationId, FunctionHostnameStatus.Creating))
        {
            return false;
        }
        EnsureAWorkerStatus(status);
        Operation = Operation.Done();
        Status = status ?? FunctionHostnameStatus.Unknown;
        NoteWhenActive();
        return true;
    }

    /// The add command gave up: the hostname rests in the state the report carries, else Failed, with the reason. Ignored,
    /// returning false, when it names another operation than the add the hostname waits on.
    internal bool CreateFailed(Guid operationId, FunctionHostnameStatus? status, string? reason, string? detail)
    {
        if (!IsWaitingOn(operationId, FunctionHostnameStatus.Creating))
        {
            return false;
        }
        EnsureAWorkerStatus(status);
        Operation = Operation.Failed(reason, detail, DateTimeOffset.UtcNow);
        Status = status ?? FunctionHostnameStatus.Failed;
        NoteWhenActive();
        return true;
    }
}
