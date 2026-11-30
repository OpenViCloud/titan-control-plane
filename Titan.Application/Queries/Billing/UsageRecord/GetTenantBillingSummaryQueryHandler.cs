using Titan.Application.Abstractions;
using Titan.Application.Services.Billing;
using Titan.Application.Queries.Billing.UsageRecord.Contracts;
using Titan.Domain.Aggregates.UsageRecord;
using Titan.Domain.Repositories;

namespace Titan.Application.Queries.Billing.UsageRecord;

/// Cost is a sum over usage_records, never a mutable running total
/// (titan-ops architecture/money-and-wallet.md#append-only-metering).
public class GetTenantBillingSummaryQueryHandler(IUsageRecordRepository usageRepo, ICurrentUser currentUser, TimeProvider clock)
{
    // See GetVmCostQueryHandler: the read path reports the constant, not the rows' Currency column.
    private const string DefaultCurrency = BillingConstants.DefaultCurrency;

    public async Task<TenantBillingSummaryQueryResult> HandleAsync(
        GetTenantBillingSummaryQuery query, CancellationToken ct = default)
    {
        var (year, month) = (query.Year, query.Month);
        var tenantId = currentUser.RequireTenantId();
        BillingInput.EnsureKeptMonth(year, month, clock.GetUtcNow());
        var records = await usageRepo.GetByTenantAndMonthAsync(tenantId, year, month, ct);

        var computeCost = records.Where(r => r.ResourceType == UsageResourceType.Compute).Sum(r => r.Cost);
        // Storage = disk + snapshot. Both occupy datastore and both are billed generically by
        // invoice generation, so both must land in the summary — otherwise TotalCost here understates what
        // the invoice charges, and the tenant is billed for a line their dashboard never showed.
        var storageCost = records
            .Where(r => r.ResourceType is UsageResourceType.Disk or UsageResourceType.Snapshot)
            .Sum(r => r.Cost);

        // Function usage is its own share: the invoice has a line for it, and a total without it would undercut the invoice
        // (the summary names the types it counts, so a type added to the meters is dropped here until it is named).
        var functionRecords = records.Where(r => r.ResourceType == UsageResourceType.Function).ToList();
        var functionCost = functionRecords.Sum(r => r.Cost);
        var perFunction = functionRecords
            .GroupBy(r => r.ResourceId)
            .Select(g => new FunctionCostSummaryLine(g.Key, g.First().ResourceName, g.Sum(r => r.Cost)))
            .OrderByDescending(f => f.TotalCost)
            .ToList();

        // Per-VM breakdown is compute-only — disk is reported at the tenant level via
        // storageCost, not attributed to a specific VM (a volume can be detached from any VM, or
        // from none).
        var perVm = records
            .Where(r => r.ResourceType == UsageResourceType.Compute)
            .GroupBy(r => r.ResourceId)
            .Select(g => new VmCostSummaryLine(g.Key, g.First().ResourceName, g.Sum(r => r.Cost)))
            .OrderByDescending(v => v.TotalCost)
            .ToList();

        return new TenantBillingSummaryQueryResult(
            $"{year:D4}-{month:D2}",
            computeCost + storageCost + functionCost,
            DefaultCurrency,
            computeCost,
            storageCost,
            functionCost,
            perVm,
            perFunction);
    }
}
