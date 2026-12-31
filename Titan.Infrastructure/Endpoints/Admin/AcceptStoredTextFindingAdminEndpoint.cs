using FastEndpoints;
using Titan.Application.Commands.Admin.StoredText;
using Titan.Application.Commands.Admin.StoredText.Contracts;

namespace Titan.Infrastructure.Endpoints.Admin;

// The admin portal's button; the route of an operator inside the cluster is Internal/AcceptStoredTextFindingEndpoint.
public class AcceptStoredTextFindingAdminEndpoint(AcceptStoredTextFindingCommandHandler handler) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Post("v1/admin/stored-text-findings/{findingId:guid}/accept");
        Roles("platform-admin");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        await handler.HandleAsync(new AcceptStoredTextFindingCommand(Route<Guid>("findingId")), ct);
        await SendNoContentAsync(ct);
    }
}
