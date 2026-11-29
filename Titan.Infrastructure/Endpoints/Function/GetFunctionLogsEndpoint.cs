using FastEndpoints;
using FluentValidation;
using Titan.Application.Queries.Compute.Function;
using Titan.Application.Queries.Compute.Function.Contracts;

namespace Titan.Infrastructure.Endpoints.Function;

// A bound request, so the spec declares since and limit.
public record GetFunctionLogsRequest([property: QueryParam] DateTimeOffset? Since, [property: QueryParam] int? Limit);

// titan-ops features/ovc-function/design.md#function-logs: the newest lines first; no since reads the last hour.
public class GetFunctionLogsEndpoint(GetFunctionLogsQueryHandler handler)
    : Endpoint<GetFunctionLogsRequest, List<FunctionLogLineQueryResult>>
{
    public override void Configure()
    {
        Get("v1/tenant/functions/{functionId:guid}/logs");
    }

    public override async Task HandleAsync(GetFunctionLogsRequest req, CancellationToken ct)
    {
        Guid functionId = Route<Guid>("functionId");
        await SendAsync(await handler.HandleAsync(new GetFunctionLogsQuery(functionId, req.Since, req.Limit), ct), cancellation: ct);
    }
}

public class GetFunctionLogsValidator : Validator<GetFunctionLogsRequest>
{
    public GetFunctionLogsValidator()
    {
        RuleFor(r => r.Limit)
            .InclusiveBetween(1, GetFunctionLogsQueryHandler.MaxLimit)
            .When(r => r.Limit != null)
            .WithMessage($"limit must be 1 to {GetFunctionLogsQueryHandler.MaxLimit}.");
        RuleFor(r => r.Since)
            .Must(since => since == null || since <= DateTimeOffset.UtcNow)
            .WithMessage("since must not be in the future.");
    }
}
