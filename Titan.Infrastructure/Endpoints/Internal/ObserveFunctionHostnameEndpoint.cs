using FastEndpoints;
using Microsoft.Extensions.Configuration;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;

namespace Titan.Infrastructure.Endpoints.Internal;

// The reconciler's observation of one hostname (titan-ops architecture/resource-lifecycle.md#callback-routes): whether
// Cloudflare and the cluster have it, and its state. Ends no request.
public class ObserveFunctionHostnameEndpoint(ObserveFunctionHostnameCommandHandler handler, IConfiguration config)
    : Endpoint<ObserveFunctionHostnameBody>
{
    public override void Configure()
    {
        Patch("internal/functions/{functionId:guid}/hostnames/{hostnameId:guid}/observation");
        AllowAnonymous();
    }

    public override async Task HandleAsync(ObserveFunctionHostnameBody body, CancellationToken ct)
    {
        string? token = HttpContext.Request.Headers["X-Internal-Token"].FirstOrDefault();
        if (!InternalTokenAuth.Matches(token, config["Internal:Token"]))
        {
            await SendUnauthorizedAsync(ct);
            return;
        }

        // A body without exists would read as "gone" and record the hostname missing; nothing is written.
        if (body.Exists == null)
        {
            await SendErrorsAsync(400, ct);
            return;
        }

        await handler.HandleAsync(new ObserveFunctionHostnameCommand(
            Route<Guid>("functionId"), Route<Guid>("hostnameId"), body.Exists.Value, body.Observed?.State), ct);
        await SendNoContentAsync(ct);
    }
}

// The worker's JSON body; ObserveFunctionHostnameCommand additionally carries the two route ids.
// Exists is required; nullable so a body without it reaches the 400 above.
public record ObserveFunctionHostnameBody(bool? Exists, FunctionHostnameObservedBody? Observed = null);
