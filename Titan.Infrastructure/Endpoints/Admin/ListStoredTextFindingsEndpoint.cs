using FastEndpoints;
using Titan.Application.Queries.Admin.StoredText;
using Titan.Application.Queries.Admin.StoredText.Contracts;

namespace Titan.Infrastructure.Endpoints.Admin;

// titan-ops architecture/background-jobs.md#stored-text-scan: ?accepted=true lists the accepted ones, absent the open ones.
public class ListStoredTextFindingsEndpoint(ListStoredTextFindingsQueryHandler handler)
    : EndpointWithoutRequest<StoredTextFindingsQueryResult>
{
    public override void Configure()
    {
        Get("v1/admin/stored-text-findings");
        Roles("platform-admin");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        bool accepted = OptionalQuery.Of<bool>(HttpContext.Request, "accepted") ?? false;
        await SendAsync(await handler.HandleAsync(new ListStoredTextFindingsQuery(accepted), ct), cancellation: ct);
    }
}
