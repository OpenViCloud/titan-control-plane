using Titan.Application.Abstractions;
using Titan.Application.Exceptions;
using Titan.Application.Queries.Compute.Function.Contracts;
using Titan.Application.Services.Compute;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;

namespace Titan.Application.Queries.Compute.Function;

// What a tenant's function printed, newest first (titan-ops features/ovc-function/design.md#function-logs). Another
// tenant's function, or a deleted one, answers like a missing one, and the store is not asked. The store keeps seven
// days: a since older than that reads from seven days ago, so the answer never depends on when the store drops a day.
public class GetFunctionLogsQueryHandler(
    IFunctionRepository functions,
    IFunctionLogStore store,
    ICurrentUser currentUser,
    TimeProvider clock)
{
    public static readonly TimeSpan Kept = TimeSpan.FromDays(7);
    public static readonly TimeSpan DefaultSpan = TimeSpan.FromHours(1);
    public const int DefaultLimit = 100;
    public const int MaxLimit = 1000;

    public async Task<List<FunctionLogLineQueryResult>> HandleAsync(GetFunctionLogsQuery query, CancellationToken ct = default)
    {
        Guid tenantId = currentUser.RequireTenantId();
        var function = await ComputeOwnership.RequireFunctionAsync(functions, tenantId, query.FunctionId, ct);
        if (function.IsDeleted)
        {
            throw new NotFoundException("FUNCTION_NOT_FOUND", "Function not found.");
        }

        DateTimeOffset now = clock.GetUtcNow();
        DateTimeOffset since = query.Since ?? now - DefaultSpan;
        if (since < now - Kept)
        {
            since = now - Kept;
        }
        IReadOnlyList<FunctionLogLine> lines;
        try
        {
            lines = await store.ReadAsync(tenantId, function.Id, since, query.Limit ?? DefaultLimit, ct);
        }
        catch (FunctionLogStoreException)
        {
            throw new ServiceUnavailableException("FUNCTION_LOGS_UNAVAILABLE", "The function's logs cannot be read right now.");
        }
        return lines.Select(l => new FunctionLogLineQueryResult(l.Time, l.VersionId, l.Stream, l.Message)).ToList();
    }
}
