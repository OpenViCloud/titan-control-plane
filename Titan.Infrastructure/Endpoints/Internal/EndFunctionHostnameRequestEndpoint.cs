using FastEndpoints;
using Microsoft.Extensions.Configuration;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;

namespace Titan.Infrastructure.Endpoints.Internal;

// The function worker reports that a hostname request's command ended
// (titan-ops architecture/resource-lifecycle.md#callback-routes); the hostname is a child, so its route sits under its
// function. 204 also when the hostname is not waiting on that request.
public class EndFunctionHostnameRequestEndpoint(EndFunctionHostnameRequestCommandHandler handler, IConfiguration config)
    : Endpoint<EndFunctionHostnameRequestBody>
{
    public override void Configure()
    {
        Patch("internal/functions/{functionId:guid}/hostnames/{hostnameId:guid}/requests/{requestId:guid}");
        AllowAnonymous();
    }

    public override async Task HandleAsync(EndFunctionHostnameRequestBody body, CancellationToken ct)
    {
        string? token = HttpContext.Request.Headers["X-Internal-Token"].FirstOrDefault();
        if (!InternalTokenAuth.Matches(token, config["Internal:Token"]))
        {
            await SendUnauthorizedAsync(ct);
            return;
        }

        await handler.HandleAsync(new EndFunctionHostnameRequestCommand(
            Route<Guid>("functionId"), Route<Guid>("hostnameId"), Route<Guid>("requestId"),
            body.Outcome, body.Observed?.State, body.Reason, body.Detail), ct);
        await SendNoContentAsync(ct);
    }
}

// The worker's JSON body; EndFunctionHostnameRequestCommand additionally carries the three route ids.
public record EndFunctionHostnameRequestBody(
    string Outcome,
    FunctionHostnameObservedBody? Observed = null,
    string? Reason = null,
    string? Detail = null);

// What the worker read of the hostname: WaitingForDns, WaitingForCertificate or Active. Shared by the request report and
// the reconciler's observation.
public record FunctionHostnameObservedBody(string? State = null);
