using Titan.Application.Commands.Billing.TenantActivation.Contracts;
using Titan.Application.Services.Billing;
using Titan.Application.Services.Compute.Function;
using Titan.Application.Services.Networking.Network;
using Titan.Domain.Aggregates.Tenant;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;
using ActivationService = Titan.Domain.Services.TenantActivation;
using TenantAggregate = Titan.Domain.Aggregates.Tenant.Tenant;

namespace Titan.Application.Commands.Billing.TenantActivation;

/// The platform admin's Active: a pending, rejected or suspended tenant becomes Active, with its wallet
/// (titan-ops architecture/tenancy-and-admin.md#approval-is-activation), and its functions are asked a resume. In Billing, not Platform: it opens the wallet, and
/// Platform reading Billing would be a module cycle.
public class ActivateTenantCommandHandler(
    ITenantRepository tenants,
    IWalletRepository wallets,
    ActivationService activation,
    DefaultNetwork defaultNetwork,
    TenantFunctionSuspension functions)
{
    public async Task HandleAsync(ActivateTenantCommand command, CancellationToken ct = default)
    {
        TenantAggregate tenant = await tenants.FindByIdForUpdateAsync(command.TenantId, ct)
            ?? throw new NotFoundException("TENANT_NOT_FOUND", "Tenant not found.");

        // A press after the tenant is already Active is the same request with its result already there
        // (titan-ops architecture/intent-and-observation.md#intent-has-identity): answer 204, save nothing.
        if (tenant.IsActive)
        {
            return;
        }

        await activation.ActivateAsync(tenant, BillingConstants.DefaultCurrency, ct);
        // A tenant coming back from Suspended or Rejected that ever had a network gets none
        // (titan-ops features/network/design.md#default-network).
        await defaultNetwork.GiveIfNeverHadOneAsync(tenant, ct);
        // A suspended tenant's functions back on the public gateway with their schedules
        // (titan-ops architecture/tenancy-and-admin.md#tenant-isolation); a tenant never suspended has nothing to resume.
        await functions.ResumeAsync(tenant.Id, ct);
        // The wallet repository's save: the wallet, the network, the functions and their commands share its DbContext.
        await wallets.SaveChangesAsync(ct);
    }
}
