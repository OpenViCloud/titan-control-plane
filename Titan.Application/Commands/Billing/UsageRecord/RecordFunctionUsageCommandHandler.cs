using Titan.Application.Abstractions;
using Titan.Application.Commands.Billing.UsageRecord.Contracts;
using Titan.Application.Options;
using Titan.Application.Services.Billing.Metering;

namespace Titan.Application.Commands.Billing.UsageRecord;

// The worker's instance counts for one function cluster (titan-ops features/ovc-function/design.md#function-billing). Changes no
// resource's status and reads no function: the count is what the cluster held, and it is billed whatever became of the
// function after (the meter names it when its row is still there). A cluster that is not the function cluster is
// CLUSTER_NOT_FOUND, like every route the worker of a function cluster calls. Authenticated by X-Internal-Token at the endpoint.
//
// Every batch handled here, an empty one too, is a success of the FunctionUsage row of core.meter_ticks, so /healthz/meters
// goes Unhealthy when the worker's count stops (titan-ops features/billing/metering/design.md#meter-liveness). The row is
// written by the first such batch, not by a migration: an env where no batch has ever been accepted has none and stays
// Healthy.
public class RecordFunctionUsageCommandHandler(
    IFunctionUsageStore store, FunctionClusterOptions clusters, IMeterTicks ticks, TimeProvider clock)
{
    public const string TickName = "FunctionUsage";

    public async Task HandleAsync(RecordFunctionUsageCommand command, CancellationToken ct = default)
    {
        clusters.ClusterOf(command.ClusterId);

        // One function at one memory twice in one batch would be the same key twice; the first one is kept.
        var written = new HashSet<(Guid, int)>();
        var samples = new List<FunctionUsageReading>();
        foreach (FunctionUsageInstances count in command.Instances)
        {
            if (count.Instances <= 0 || !written.Add((count.FunctionId, count.MemoryMiB)))
            {
                continue;
            }
            samples.Add(new FunctionUsageReading(count.FunctionId, count.TenantId, count.MemoryMiB, command.SampledAt, count.Instances));
        }

        if (samples.Count > 0)
        {
            await store.AddAsync(samples, ct);
        }
        await ticks.RecordAsync(TickName, true, clock.GetUtcNow(), ct);
    }
}
