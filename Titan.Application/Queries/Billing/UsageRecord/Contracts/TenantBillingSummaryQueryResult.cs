namespace Titan.Application.Queries.Billing.UsageRecord.Contracts;

public record TenantBillingSummaryQueryResult(
    string Month, decimal TotalCost, string Currency,
    decimal ComputeCost, decimal StorageCost,
    // The minutes the tenant's function instances were alive and its cron runs ran, at the price of their size (titan-ops features/ovc-function/design.md#function-billing).
    decimal FunctionCost,
    IReadOnlyList<VmCostSummaryLine> PerVm,
    IReadOnlyList<FunctionCostSummaryLine> PerFunction);
