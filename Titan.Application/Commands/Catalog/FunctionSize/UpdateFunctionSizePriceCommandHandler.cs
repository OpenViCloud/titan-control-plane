using Microsoft.Extensions.Logging;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Catalog.FunctionSize.Contracts;
using Titan.Domain.Aggregates.AdminAuditLog;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;

namespace Titan.Application.Commands.Catalog.FunctionSize;

/// Admin price change (titan-ops architecture/money-and-wallet.md#price-belongs-to-offering), recorded in the append-only admin
/// audit trail in the same save. Returns nothing (titan-ops architecture/http-contract.md#commands-return-no-data).
public class UpdateFunctionSizePriceCommandHandler(
    IFunctionSizeRepository repo,
    IAdminAuditLogRepository auditLog,
    ICurrentUser currentUser,
    ILogger<UpdateFunctionSizePriceCommandHandler> logger)
{
    public const string PriceChangeAction = "pricing.function_size.change";
    public const string PriceChangeResourceType = "function_size";

    public async Task HandleAsync(UpdateFunctionSizePriceCommand command, CancellationToken ct = default)
    {
        var (memoryMiB, pricePerHour) = command;

        var size = await repo.FindByMemoryAsync(memoryMiB, ct)
            ?? throw new NotFoundException("FUNCTION_SIZE_NOT_FOUND", $"Function size '{memoryMiB}' MiB does not exist.");

        var oldPrice = size.PricePerHour;
        size.ChangePrice(pricePerHour);

        auditLog.Add(AdminAuditLog.CreatePlatform(
            PriceChangeAction, currentUser.KeycloakUserId, PriceChangeResourceType,
            resourceKey: memoryMiB.ToString(System.Globalization.CultureInfo.InvariantCulture),
            detail: $"{oldPrice} -> {pricePerHour.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));

        await repo.SaveAsync(ct);

        logger.LogInformation(
            "Function size {MemoryMiB} MiB price changed {OldPrice} -> {NewPrice} by {Actor}",
            memoryMiB, oldPrice, pricePerHour, currentUser.KeycloakUserId);
    }
}
