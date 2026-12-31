using FastEndpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Titan.Infrastructure.Persistence;

namespace Titan.Infrastructure.Endpoints.Internal;

/// An operator has read the value and it is harmless: its alert ends until the value changes. The customer's row is not
/// touched (titan-ops architecture/background-jobs.md#stored-text-scan).
public class AcceptStoredTextFindingEndpoint(
    TitanDbContext db, TimeProvider clock, IConfiguration config, ILogger<AcceptStoredTextFindingEndpoint> logger)
    : EndpointWithoutRequest
{
    public override void Configure()
    {
        Post("internal/stored-text-findings/{findingId:guid}/accept");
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

        Guid id = Route<Guid>("findingId");
        DateTimeOffset now = clock.GetUtcNow();
        int found = await db.StoredTextFindings.Where(f => f.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(f => f.AcceptedAt, f => f.AcceptedAt ?? now), ct);
        if (found == 0)
        {
            await SendNotFoundAsync(ct);
            return;
        }
        logger.LogInformation("Stored text finding {FindingId} accepted", id);
        await SendNoContentAsync(ct);
    }
}
