using FastEndpoints;
using FluentValidation;
using Microsoft.Extensions.Configuration;
using Titan.Application.Commands.Billing.UsageRecord;
using Titan.Application.Commands.Billing.UsageRecord.Contracts;

namespace Titan.Infrastructure.Endpoints.Internal;

// The worker's instance counts for one function cluster, sent every minute (titan-ops features/ovc-function/design.md#function-billing).
// Not an observation and not the end of a request: it changes no resource's status. 204 also when nothing was written.
public class RecordFunctionUsageEndpoint(RecordFunctionUsageCommandHandler handler, IConfiguration config)
    : Endpoint<RecordFunctionUsageBody>
{
    public override void Configure()
    {
        Post("internal/clusters/{clusterId}/function-usage");
        AllowAnonymous();
        // The validator's verdict on a well-formed body waits for the token check below.
        DontThrowIfValidationFails();
    }

    public override async Task HandleAsync(RecordFunctionUsageBody body, CancellationToken ct)
    {
        string? token = HttpContext.Request.Headers["X-Internal-Token"].FirstOrDefault();
        if (!InternalTokenAuth.Matches(token, config["Internal:Token"]))
        {
            await SendUnauthorizedAsync(ct);
            return;
        }

        if (ValidationFailed || body == null)
        {
            await SendErrorsAsync(400, ct);
            return;
        }

        // The validator has refused every null below.
        var counts = new List<FunctionUsageInstances>();
        foreach (FunctionUsageInstancesBody count in body.Instances!)
        {
            counts.Add(new FunctionUsageInstances(count.FunctionId!.Value, count.TenantId!.Value, count.MemoryMiB!.Value, count.Instances!.Value));
        }
        await handler.HandleAsync(
            new RecordFunctionUsageCommand(Route<string>("clusterId")!, body.SampledAt!.Value, counts), ct);
        await SendNoContentAsync(ct);
    }
}

// The worker's JSON body; the command additionally carries the route's cluster. Every field is nullable so a missing one
// reaches the validator instead of binding as 0.
public record RecordFunctionUsageBody(DateTimeOffset? SampledAt, List<FunctionUsageInstancesBody>? Instances);

public record FunctionUsageInstancesBody(Guid? FunctionId, Guid? TenantId, int? MemoryMiB, int? Instances);

public class RecordFunctionUsageValidator : Validator<RecordFunctionUsageBody>
{
    public RecordFunctionUsageValidator()
    {
        RuleFor(b => b.SampledAt).NotNull();
        RuleFor(b => b.Instances).NotNull();
        RuleForEach(b => b.Instances).NotNull().ChildRules(count =>
        {
            count.RuleFor(c => c.FunctionId).NotNull().NotEqual(Guid.Empty);
            count.RuleFor(c => c.TenantId).NotNull().NotEqual(Guid.Empty);
            count.RuleFor(c => c.MemoryMiB).NotNull().GreaterThan(0);
            // A zero count is read and left out by the handler, so a stray one does not cost every function its minute.
            count.RuleFor(c => c.Instances).NotNull().GreaterThanOrEqualTo(0);
        });
    }
}
