using System.Text.Json;
using FastEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Admin.StoredText;
using Titan.Application.Commands.Admin.StoredText.Contracts;
using Titan.Application.Queries.Admin.StoredText;
using Titan.Application.Queries.Admin.StoredText.Contracts;
using Titan.Domain.Exceptions;
using Titan.Infrastructure.Endpoints.Admin;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

/// What a platform admin sees of the stored text findings, and what accepting one records
/// (titan-ops architecture/background-jobs.md#stored-text-scan).
public class StoredTextFindingAdminTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 8, 0, 0, TimeSpan.Zero);
    private readonly Mock<IStoredTextFindingStore> _store = new();
    private readonly FakeAdminAuditLogRepository _audit = new();

    private static StoredTextFindingRow Finding(DateTimeOffset? acceptedAt = null) =>
        new(Guid.NewGuid(), "vms", "user_data", "row-1", "html", "html-tag", Now.AddHours(-1), acceptedAt);

    private AcceptStoredTextFindingCommandHandler Accept() => new(
        _store.Object, _audit, Mock.Of<ICurrentUser>(u => u.KeycloakUserId == "admin-1"),
        new FixedClock(Now), NullLogger<AcceptStoredTextFindingCommandHandler>.Instance);

    private void Holds(StoredTextFindingRow finding) =>
        _store.Setup(s => s.StageAcceptAsync(finding.Id, Now, It.IsAny<CancellationToken>())).ReturnsAsync(finding);

    [Fact]
    public async Task Accepting_RecordsWhoWhereAndWhichRule()
    {
        StoredTextFindingRow finding = Finding();
        Holds(finding);

        await Accept().HandleAsync(new AcceptStoredTextFindingCommand(finding.Id));

        var entry = Assert.Single(_audit.Staged);
        Assert.Equal(("stored_text.accept", "admin-1", "stored_text_finding", finding.Id.ToString()),
            (entry.Action, entry.ActorKeycloakUserId, entry.ResourceType, entry.ResourceKey));
        Assert.Equal("vms.user_data row=row-1 rule=html-tag", entry.Detail);
        Assert.Equal(Guid.Empty, entry.OwnerTenantId);
    }

    [Fact]
    public async Task AcceptingAFindingWithNoRuleYet_RecordsItsKind()
    {
        StoredTextFindingRow finding = Finding() with { Rule = null };
        Holds(finding);

        await Accept().HandleAsync(new AcceptStoredTextFindingCommand(finding.Id));

        Assert.Equal("vms.user_data row=row-1 rule=html", Assert.Single(_audit.Staged).Detail);
    }

    [Fact]
    public async Task AcceptingAgain_Succeeds_AndRecordsNothing()
    {
        StoredTextFindingRow finding = Finding(acceptedAt: Now.AddMinutes(-5));
        Holds(finding);

        await Accept().HandleAsync(new AcceptStoredTextFindingCommand(finding.Id));

        Assert.Empty(_audit.Staged);
    }

    [Fact]
    public async Task AcceptingAnUnknownFinding_IsNotFound()
    {
        var error = await Assert.ThrowsAsync<NotFoundException>(() => Accept().HandleAsync(new AcceptStoredTextFindingCommand(Guid.NewGuid())));

        Assert.Equal("STORED_TEXT_FINDING_NOT_FOUND", error.Code);
        Assert.Empty(_audit.Staged);
    }

    // The value is the customer's: a new field that carries it, or its hash, must fail here before it reaches a browser.
    [Fact]
    public async Task TheList_CarriesWhereAndWhichRule_AndNothingOfTheValue()
    {
        _store.Setup(s => s.CountAsync(default)).ReturnsAsync(new StoredTextFindingCounts(Open: 1, Accepted: 4));
        _store.Setup(s => s.ListAsync(false, ListStoredTextFindingsQueryHandler.MaxLimit, default)).ReturnsAsync([Finding()]);

        StoredTextFindingsQueryResult result = await new ListStoredTextFindingsQueryHandler(_store.Object)
            .HandleAsync(new ListStoredTextFindingsQuery(Accepted: false));

        Assert.Equal((1, 4), (result.OpenCount, result.AcceptedCount));
        JsonElement row = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web).GetProperty("findings")[0];
        Assert.Equal(["acceptedAt", "column", "firstSeenAt", "id", "kind", "rowKey", "rule", "table"],
            row.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public void Listing_RequiresPlatformAdminRole_AndNoAnonymousAccess()
    {
        var ep = Factory.Create<ListStoredTextFindingsEndpoint>(new ListStoredTextFindingsQueryHandler(_store.Object));

        Assert.Equal(["platform-admin"], ep.Definition.AllowedRoles!);
        Assert.Null(ep.Definition.AnonymousVerbs);
    }

    [Fact]
    public void Accepting_RequiresPlatformAdminRole_AndNoAnonymousAccess()
    {
        var ep = Factory.Create<AcceptStoredTextFindingAdminEndpoint>(Accept());

        Assert.Equal(["platform-admin"], ep.Definition.AllowedRoles!);
        Assert.Null(ep.Definition.AnonymousVerbs);
    }
}
