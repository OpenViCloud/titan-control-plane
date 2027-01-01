using Titan.Domain.Exceptions;
using Titan.Domain.Values;

namespace Titan.Domain.Aggregates.Function;

public partial class Function
{
    // ---- Custom hostnames: the function routes each call to the hostname it names
    // (titan-ops architecture/code-structure.md#child-entity). Logic stays on FunctionHostname; this is the way in.

    /// The most custom hostnames a tenant holds over all its functions, free
    /// (titan-ops features/ovc-function/design.md#function-custom-domain). A constant, not a TenantQuota cap.
    public const int MaxHostnamesPerTenant = 5;

    /// A hostname not Active once this long after it was added is removed by the expiry job, so that no tenant holds a
    /// name it cannot point at Titan.
    public static readonly TimeSpan HostnamesExpireUnactivatedAfter = TimeSpan.FromDays(7);

    /// Intent: a new hostname routing to this function, with the id the handler chose. A version must have run on the
    /// function's Knative Service (ServedName), which the mapping points at, and the function not be deleted or
    /// being deleted. The ticket carries the Service's name. Uniqueness over Titan and the tenant's count are the handler's.
    public OperationTicket AddHostname(Guid hostnameId, CustomHostname hostname)
    {
        if (IsDeletedOrDeleting)
        {
            throw new BusinessException("INVALID_STATUS", "A hostname cannot be added to a function that is deleted or being deleted.");
        }
        if (ServedName is null)
        {
            throw new BusinessException("INVALID_STATUS", "A version of the function must have been deployed successfully before a hostname is added to it.");
        }
        FunctionHostname added = FunctionHostname.Create(hostnameId, Id, TenantId, hostname);
        _hostnames.Add(added);
        return OperationTicket.Of(added.PendingAdd(), ServedName);
    }

    /// A hostname this function does not have answers like a missing one, the same 404 the handler gives a hostname of
    /// another function.
    private FunctionHostname GetHostname(Guid hostnameId)
    {
        foreach (FunctionHostname hostname in _hostnames)
        {
            if (hostname.Id == hostnameId)
            {
                return hostname;
            }
        }
        throw new NotFoundException("FUNCTION_HOSTNAME_NOT_FOUND", "Hostname not found.");
    }

    /// Intent on one hostname: its delete goes through the worker; returns the operation for the command.
    public Guid DeleteHostname(Guid hostnameId) => GetHostname(hostnameId).Delete();

    /// The reports of the hostname's own commands; each is false when it names another operation than the one the hostname
    /// waits on, which its status says.
    public bool HostnameCreateSucceeded(Guid hostnameId, Guid operationId, FunctionHostnameStatus? observedState) =>
        GetHostname(hostnameId).CreateSucceeded(operationId, observedState);

    public bool HostnameCreateFailed(Guid hostnameId, Guid operationId, FunctionHostnameStatus? observedState,
        string? reason, string? detail) =>
        GetHostname(hostnameId).CreateFailed(operationId, observedState, reason, detail);

    public bool HostnameDeleteSucceeded(Guid hostnameId, Guid operationId) =>
        GetHostname(hostnameId).DeleteSucceeded(operationId);

    public bool HostnameDeleteFailed(Guid hostnameId, Guid operationId, FunctionHostnameStatus? observedState,
        string? reason, string? detail) =>
        GetHostname(hostnameId).DeleteFailed(operationId, observedState, reason, detail);

    // Observations of one hostname (titan-ops architecture/intent-and-observation.md#observation-converges).

    public void MarkHostnameObserved(Guid hostnameId, FunctionHostnameStatus state) =>
        GetHostname(hostnameId).MarkObserved(state);

    public void MarkHostnameNotFound(Guid hostnameId) => GetHostname(hostnameId).MarkNotFound();

    /// The hostnames still on Cloudflare and the cluster as far as Titan knows, which the function's delete command removes.
    public IEnumerable<string> HostnamesForDelete =>
        _hostnames.Where(h => !h.IsDeleted).Select(h => h.Hostname.Value);

    /// An add or a delete of a hostname waits on its command.
    private bool AHostnameIsWaiting => _hostnames.Any(h => h.IsWaiting);
}
