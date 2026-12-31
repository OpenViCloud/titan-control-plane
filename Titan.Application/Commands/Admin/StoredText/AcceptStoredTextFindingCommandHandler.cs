using Microsoft.Extensions.Logging;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Admin.StoredText.Contracts;
using Titan.Domain.Aggregates.AdminAuditLog;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;

namespace Titan.Application.Commands.Admin.StoredText;

/// A platform admin says a finding is harmless: its alert ends until the value changes, and the audit log keeps who said so
/// (titan-ops architecture/tenancy-and-admin.md#admin-audit). The customer's row is not touched.
public class AcceptStoredTextFindingCommandHandler(
    IStoredTextFindingStore findings,
    IAdminAuditLogRepository auditLog,
    ICurrentUser currentUser,
    TimeProvider clock,
    ILogger<AcceptStoredTextFindingCommandHandler> logger)
{
    public const string Action = "stored_text.accept";
    public const string ResourceType = "stored_text_finding";

    public async Task HandleAsync(AcceptStoredTextFindingCommand command, CancellationToken ct = default)
    {
        StoredTextFindingRow finding = await findings.StageAcceptAsync(command.FindingId, clock.GetUtcNow(), ct)
            ?? throw new NotFoundException("STORED_TEXT_FINDING_NOT_FOUND", "Stored text finding not found.");
        bool isRepeat = finding.AcceptedAt != null;
        if (isRepeat)
        {
            return;
        }

        string rule = finding.Rule ?? finding.Kind;
        auditLog.Add(AdminAuditLog.CreatePlatform(
            Action, currentUser.KeycloakUserId, ResourceType,
            resourceKey: finding.Id.ToString(),
            detail: $"{finding.Table}.{finding.Column} row={finding.RowKey} rule={rule}"));
        await auditLog.SaveAsync(ct);

        logger.LogInformation("Stored text finding {FindingId} accepted by {Actor}", finding.Id, currentUser.KeycloakUserId);
    }
}
