namespace Titan.Application.Commands.Billing.UsageRecord.Contracts;

// One batch of the worker's counts (instances alive, and cron-run minutes) for one function cluster, all counted at SampledAt
// (titan-ops features/ovc-function/design.md#function-billing).
public record RecordFunctionUsageCommand(string ClusterId, DateTimeOffset SampledAt, IReadOnlyList<FunctionUsageInstances> Instances);

public record FunctionUsageInstances(Guid FunctionId, Guid TenantId, int MemoryMiB, int Instances);
