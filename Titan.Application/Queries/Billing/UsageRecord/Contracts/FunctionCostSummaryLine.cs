namespace Titan.Application.Queries.Billing.UsageRecord.Contracts;

// One function at one size in the month, named as the usage record names it ("api (256 MiB)"): a function that changed size
// in the month is a line for each (titan-ops features/ovc-function/design.md#function-billing).
public record FunctionCostSummaryLine(Guid ResourceId, string Name, decimal TotalCost);
