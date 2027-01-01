using FastEndpoints;
using Microsoft.Extensions.Configuration;
using Titan.Application.Queries.Compute.Function;
using Titan.Application.Queries.Compute.Function.Contracts;

namespace Titan.Infrastructure.Endpoints.Internal;

// The function worker's sweep asks what Titan records of the functions it found on its cluster
// (titan-ops features/ovc-function/design.md#leftover-sweep): ?clusterId=&ids=<id>,<id>. An id that is not a Guid is the
// caller's bug, and so is a list over the limit, which keeps the URL short: the whole request is refused.
public class ListFunctionStatesEndpoint(ListFunctionStatesQueryHandler handler, IConfiguration config)
    : EndpointWithoutRequest<List<FunctionStateQueryResult>>
{
    public const int MaxIds = 100;

    public override void Configure()
    {
        Get("internal/reconcile/functions/states");
        AllowAnonymous();
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        string? token = HttpContext.Request.Headers["X-Internal-Token"].FirstOrDefault();
        if (!InternalTokenAuth.Matches(token, config["Internal:Token"]))
        {
            await SendUnauthorizedAsync(ct);
            return;
        }

        string? clusterId = ClusterQuery.From(HttpContext.Request);
        List<Guid>? ids = IdsOf(HttpContext.Request.Query["ids"].FirstOrDefault());
        if (string.IsNullOrEmpty(clusterId) || ids == null)
        {
            await SendErrorsAsync(400, ct);
            return;
        }

        await SendAsync(await handler.HandleAsync(new ListFunctionStatesQuery(clusterId, ids), ct), cancellation: ct);
    }

    // Null when the list is missing, too long, or holds something that is not an id.
    private static List<Guid>? IdsOf(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        string[] parts = text.Split(',');
        if (parts.Length > MaxIds)
        {
            return null;
        }
        var ids = new List<Guid>();
        foreach (string part in parts)
        {
            if (!Guid.TryParse(part, out Guid id))
            {
                return null;
            }
            ids.Add(id);
        }
        return ids;
    }
}
