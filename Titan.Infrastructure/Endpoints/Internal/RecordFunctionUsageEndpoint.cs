using System.Text.Json;
using FastEndpoints;
using FluentValidation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Titan.Application.Commands.Billing.UsageRecord;
using Titan.Application.Commands.Billing.UsageRecord.Contracts;

namespace Titan.Infrastructure.Endpoints.Internal;

// The worker's counts for one function cluster, sent every minute (titan-ops features/ovc-function/design.md#function-billing):
// the instances alive and the minutes of the cron runs that just ended, in one count of each function and memory.
// Not an observation and not the end of a request: it changes no resource's status. 204 also when nothing was written.
//
// A count is read on its own: one the control plane cannot read (not an object; an id missing, empty, all zeros or not a
// Guid; a memory missing, not an integer or not above 0; a count missing, not an integer or negative) is left out and the
// rest of the batch is stored, so one bad pod does not cost every function its minute. A body that cannot be read as a
// batch at all is refused whole.
public class RecordFunctionUsageEndpoint(
    RecordFunctionUsageCommandHandler handler, IConfiguration config, ILogger<RecordFunctionUsageEndpoint> logger)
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

        string clusterId = Route<string>("clusterId")!;
        var counts = new List<FunctionUsageInstances>();
        int leftOut = 0;
        // The validator has refused a null list.
        foreach (JsonElement item in body.Instances!)
        {
            FunctionUsageInstances? count = CountOf(item);
            if (count == null)
            {
                leftOut++;
                continue;
            }
            counts.Add(count);
        }
        if (leftOut > 0)
        {
            logger.LogWarning("Function usage of cluster {ClusterId}: {LeftOut} of {Total} counts could not be read and were left out",
                clusterId, leftOut, body.Instances!.Count);
        }

        await handler.HandleAsync(new RecordFunctionUsageCommand(clusterId, body.SampledAt!.Value, counts), ct);
        await SendNoContentAsync(ct);
    }

    // Null when the count cannot be read. A zero count is read and left out by the handler.
    private static FunctionUsageInstances? CountOf(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        Guid? functionId = IdOf(item, "functionId");
        Guid? tenantId = IdOf(item, "tenantId");
        int? memoryMiB = NumberOf(item, "memoryMiB");
        int? instances = NumberOf(item, "instances");
        if (functionId == null || tenantId == null || memoryMiB == null || instances == null)
        {
            return null;
        }
        if (memoryMiB.Value <= 0 || instances.Value < 0)
        {
            return null;
        }
        return new FunctionUsageInstances(functionId.Value, tenantId.Value, memoryMiB.Value, instances.Value);
    }

    private static Guid? IdOf(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        if (!Guid.TryParse(value.GetString(), out Guid id) || id == Guid.Empty)
        {
            return null;
        }
        return id;
    }

    private static int? NumberOf(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number)
        {
            return null;
        }
        if (!value.TryGetInt32(out int number))
        {
            return null;
        }
        return number;
    }
}

// The worker's JSON body; the command additionally carries the route's cluster. The counts stay JSON so each is read on its
// own: a typed list would refuse the whole body for one id that is not a Guid.
public record RecordFunctionUsageBody(DateTimeOffset? SampledAt, List<JsonElement>? Instances);

public class RecordFunctionUsageValidator : Validator<RecordFunctionUsageBody>
{
    public RecordFunctionUsageValidator()
    {
        RuleFor(b => b.SampledAt).NotNull();
        RuleFor(b => b.Instances).NotNull();
    }
}
