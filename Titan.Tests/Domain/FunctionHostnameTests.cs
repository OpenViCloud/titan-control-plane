using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;

namespace Titan.Tests.Domain;

// A function's custom hostnames (titan-ops features/ovc-function/design.md#function-custom-domain): what a customer may
// name, and the moves of a hostname from its add to its delete.
public class FunctionHostnameTests
{
    [Theory]
    [InlineData("api.example.com", "api.example.com")]
    [InlineData("  API.Example.COM.  ", "api.example.com")]
    [InlineData("xn--bcher-kva.example", "xn--bcher-kva.example")]
    [InlineData("a-b.c1.io", "a-b.c1.io")]
    [InlineData("xovc-run.com", "xovc-run.com")]
    [InlineData("ovc-run.com.example.org", "ovc-run.com.example.org")]
    public void Parse_AcceptsADnsName_InLowerCaseWithoutTheTrailingDot(string typed, string stored)
    {
        Assert.Equal(stored, CustomHostname.Parse(typed).Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("localhost")]
    [InlineData("*.example.com")]
    [InlineData("a.*.example.com")]
    [InlineData("-a.example.com")]
    [InlineData("a-.example.com")]
    [InlineData("a..example.com")]
    [InlineData("a_b.example.com")]
    [InlineData("1.2.3.4")]
    [InlineData("example.123")]
    [InlineData("bücher.example")]
    [InlineData("Kelvin.example")]
    [InlineData("http://a.example.com")]
    [InlineData("a.example.com/path")]
    [InlineData("ovc-run.com")]
    [InlineData("fn123.ovc-run.com")]
    [InlineData("OPENVICLOUD.COM.")]
    [InlineData("www.openvicloud.com")]
    public void Parse_RefusesWhatIsNotACustomersName(string? typed)
    {
        var error = Assert.Throws<BusinessException>(() => CustomHostname.Parse(typed));
        Assert.Equal("INVALID_FUNCTION_HOSTNAME", error.Code);
    }

    [Fact]
    public void Parse_TakesALabelOf63_AndANameOf253_ButNotOneMore()
    {
        string label63 = new('a', 63);
        CustomHostname.Parse(label63 + ".example.com");
        Assert.Throws<BusinessException>(() => CustomHostname.Parse(new string('a', 64) + ".example.com"));

        string name253 = string.Join(".", Enumerable.Repeat(label63, 3)) + "." + new string('b', 61);
        Assert.Equal(253, name253.Length);
        CustomHostname.Parse(name253);
        Assert.Throws<BusinessException>(() => CustomHostname.Parse(name253 + "b"));
    }

    private static Function ADeployedFunction()
    {
        Function function = TestFunctions.AFunction();
        function.Running();
        return function;
    }

    private static (Function, FunctionHostname, Guid) Adding(string name = "api.example.com")
    {
        Function function = ADeployedFunction();
        Guid id = Guid.NewGuid();
        var ticket = function.AddHostname(id, CustomHostname.Parse(name));
        return (function, function.Hostnames.Single(h => h.Id == id), ticket.OperationId);
    }

    private static (Function, FunctionHostname) Resting(FunctionHostnameStatus state)
    {
        var (function, hostname, operationId) = Adding();
        function.HostnameCreateSucceeded(hostname.Id, operationId, state);
        return (function, hostname);
    }

    [Fact]
    public void AddHostname_ToADeployedFunction_IsCreating_AndTheTicketNamesItsService()
    {
        Function function = ADeployedFunction();
        Guid id = Guid.NewGuid();

        var ticket = function.AddHostname(id, CustomHostname.Parse("api.example.com"));

        FunctionHostname hostname = Assert.Single(function.Hostnames);
        Assert.Equal(id, hostname.Id);
        Assert.Equal(FunctionHostnameStatus.Creating, hostname.Status);
        Assert.Equal(hostname.Operation.PendingId, ticket.OperationId);
        Assert.Equal(function.ExternalId, ticket.ProviderId);
        Assert.Equal(function.TenantId, hostname.TenantId);
        Assert.True(hostname.OccupiesQuota);
    }

    [Fact]
    public void AddHostname_ToAFunctionNeverDeployed_IsRefused()
    {
        Function function = TestFunctions.AFunction();

        var error = Assert.Throws<BusinessException>(() => function.AddHostname(Guid.NewGuid(), CustomHostname.Parse("a.example.com")));

        Assert.Equal("INVALID_STATUS", error.Code);
        Assert.Empty(function.Hostnames);
    }

    [Fact]
    public void AddHostname_ToAFunctionBeingDeletedOrDeleted_IsRefused()
    {
        Function deleting = ADeployedFunction();
        Guid deleteId = deleting.Delete()!.OperationId;
        Assert.Equal("INVALID_STATUS",
            Assert.Throws<BusinessException>(() => deleting.AddHostname(Guid.NewGuid(), CustomHostname.Parse("a.example.com"))).Code);

        deleting.DeleteSucceeded(deleteId);
        Assert.Equal("INVALID_STATUS",
            Assert.Throws<BusinessException>(() => deleting.AddHostname(Guid.NewGuid(), CustomHostname.Parse("a.example.com"))).Code);
    }

    [Theory]
    [InlineData(FunctionHostnameStatus.WaitingForDns)]
    [InlineData(FunctionHostnameStatus.WaitingForCertificate)]
    [InlineData(FunctionHostnameStatus.Active)]
    public void CreateSucceeded_RestsInTheStateTheWorkerRead(FunctionHostnameStatus state)
    {
        var (function, hostname, operationId) = Adding();

        Assert.True(function.HostnameCreateSucceeded(hostname.Id, operationId, state));

        Assert.Equal(state, hostname.Status);
        Assert.Null(hostname.Operation.PendingId);
        Assert.Equal(state == FunctionHostnameStatus.Active, hostname.ActivatedAt != null);
    }

    [Fact]
    public void CreateSucceeded_WithoutAState_IsUnknown_AndAForeignStateIsRefused()
    {
        var (function, hostname, operationId) = Adding();
        Assert.Throws<BusinessException>(() => function.HostnameCreateSucceeded(hostname.Id, operationId, FunctionHostnameStatus.Deleted));

        function.HostnameCreateSucceeded(hostname.Id, operationId, null);

        Assert.Equal(FunctionHostnameStatus.Unknown, hostname.Status);
    }

    [Fact]
    public void CreateFailed_WithoutAState_IsFailed_WithTheReason_AndAStateItRead_RestsInIt()
    {
        var (function, failed, operationId) = Adding();
        Assert.True(function.HostnameCreateFailed(failed.Id, operationId, null, "CloudflareRefused", "raw"));
        Assert.Equal(FunctionHostnameStatus.Failed, failed.Status);
        Assert.Equal("CloudflareRefused", failed.Operation.FailureReason);

        var (other, read, readOperationId) = Adding();
        other.HostnameCreateFailed(read.Id, readOperationId, FunctionHostnameStatus.WaitingForDns, "MappingRefused", null);
        Assert.Equal(FunctionHostnameStatus.WaitingForDns, read.Status);
    }

    [Fact]
    public void AReportOfAnotherOperation_IsIgnored()
    {
        var (function, hostname, _) = Adding();

        Assert.False(function.HostnameCreateSucceeded(hostname.Id, Guid.NewGuid(), FunctionHostnameStatus.Active));
        Assert.False(function.HostnameCreateFailed(hostname.Id, Guid.NewGuid(), null, "x", null));
        Assert.False(function.HostnameDeleteSucceeded(hostname.Id, Guid.NewGuid()));

        Assert.Equal(FunctionHostnameStatus.Creating, hostname.Status);
    }

    [Fact]
    public void AHostnameThisFunctionDoesNotHave_IsNotFound()
    {
        Function function = ADeployedFunction();

        var error = Assert.Throws<NotFoundException>(() => function.DeleteHostname(Guid.NewGuid()));

        Assert.Equal("FUNCTION_HOSTNAME_NOT_FOUND", error.Code);
    }

    [Theory]
    [InlineData(FunctionHostnameStatus.WaitingForDns)]
    [InlineData(FunctionHostnameStatus.Active)]
    public void Delete_WaitsForTheRemove_ThenTheHostnameIsDeleted_AndStopsCounting(FunctionHostnameStatus state)
    {
        var (function, hostname) = Resting(state);

        Guid removeId = function.DeleteHostname(hostname.Id);

        Assert.Equal(FunctionHostnameStatus.Deleting, hostname.Status);
        Assert.False(hostname.OccupiesQuota);
        Assert.True(function.HostnameDeleteSucceeded(hostname.Id, removeId));
        Assert.Equal(FunctionHostnameStatus.Deleted, hostname.Status);
        Assert.Empty(function.HostnamesForDelete);
    }

    [Fact]
    public void Delete_OfAFailedAdd_StillAsksTheWorker()
    {
        var (function, hostname, operationId) = Adding();
        function.HostnameCreateFailed(hostname.Id, operationId, null, "x", null);

        function.DeleteHostname(hostname.Id);

        Assert.Equal(FunctionHostnameStatus.Deleting, hostname.Status);
    }

    [Fact]
    public void Delete_WhileTheAddWaits_OrAgain_IsRefused()
    {
        var (function, hostname, _) = Adding();
        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => function.DeleteHostname(hostname.Id)).Code);

        var (other, active) = Resting(FunctionHostnameStatus.Active);
        other.DeleteHostname(active.Id);
        Assert.True(active.IsDeletedOrDeleting);
        Assert.Throws<BusinessException>(() => other.DeleteHostname(active.Id));
    }

    [Fact]
    public void DeleteFailed_RestsInTheStateItHeld_WithTheReason()
    {
        var (function, hostname) = Resting(FunctionHostnameStatus.Active);
        Guid removeId = function.DeleteHostname(hostname.Id);

        Assert.True(function.HostnameDeleteFailed(hostname.Id, removeId, null, "CloudflareDown", null));

        Assert.Equal(FunctionHostnameStatus.Active, hostname.Status);
        Assert.Equal("CloudflareDown", hostname.Operation.FailureReason);
        Assert.True(hostname.OccupiesQuota);
    }

    [Fact]
    public void Observation_AtRest_MovesTheStatus_AndRemembersTheFirstActive()
    {
        var (function, hostname) = Resting(FunctionHostnameStatus.WaitingForDns);

        function.MarkHostnameObserved(hostname.Id, FunctionHostnameStatus.Active);
        DateTimeOffset? first = hostname.ActivatedAt;
        function.MarkHostnameObserved(hostname.Id, FunctionHostnameStatus.WaitingForCertificate);
        function.MarkHostnameObserved(hostname.Id, FunctionHostnameStatus.Active);

        Assert.NotNull(first);
        Assert.Equal(first, hostname.ActivatedAt);
        function.MarkHostnameNotFound(hostname.Id);
        Assert.Equal(FunctionHostnameStatus.NotFound, hostname.Status);
    }

    [Fact]
    public void Observation_WhileAnOperationWaits_OnlyRecordsWhatWasSeen()
    {
        var (function, hostname, _) = Adding();

        function.MarkHostnameObserved(hostname.Id, FunctionHostnameStatus.Active);

        Assert.Equal(FunctionHostnameStatus.Creating, hostname.Status);
        Assert.Equal(FunctionHostnameStatus.Active, hostname.Operation.LastSeenStatus);
        Assert.Null(hostname.ActivatedAt);
    }

    [Fact]
    public void Observation_LeavesAFailedAddAndADeletedHostnameAsTheyAre()
    {
        var (function, failed, operationId) = Adding();
        function.HostnameCreateFailed(failed.Id, operationId, null, "x", null);
        function.MarkHostnameObserved(failed.Id, FunctionHostnameStatus.Active);
        function.MarkHostnameNotFound(failed.Id);
        Assert.Equal(FunctionHostnameStatus.Failed, failed.Status);

        var (other, gone) = Resting(FunctionHostnameStatus.Active);
        other.HostnameDeleteSucceeded(gone.Id, other.DeleteHostname(gone.Id));
        other.MarkHostnameObserved(gone.Id, FunctionHostnameStatus.Active);
        Assert.Equal(FunctionHostnameStatus.Deleted, gone.Status);
    }

    [Fact]
    public void FunctionDelete_IsRefusedWhileAHostnameWaits_AndItsDoneEndsEveryHostname()
    {
        var (function, adding, operationId) = Adding();
        Assert.Equal("INVALID_STATUS", Assert.Throws<BusinessException>(() => function.Delete()).Code);

        function.HostnameCreateSucceeded(adding.Id, operationId, FunctionHostnameStatus.Active);
        Assert.Equal(["api.example.com"], function.HostnamesForDelete);
        Guid deleteId = function.Delete()!.OperationId;
        Assert.True(function.DeleteSucceeded(deleteId));

        Assert.All(function.Hostnames, h => Assert.Equal(FunctionHostnameStatus.Deleted, h.Status));
    }

    [Fact]
    public void IsExpiredAt_OnlyAHostnameNeverActive_AddedSevenDaysAgo_WithNothingWaiting()
    {
        var (_, waiting) = Resting(FunctionHostnameStatus.WaitingForDns);
        var (_, active) = Resting(FunctionHostnameStatus.Active);
        var (_, adding, _) = Adding();
        DateTimeOffset week = waiting.CreatedAt + Function.HostnamesExpireUnactivatedAfter;

        Assert.False(waiting.IsExpiredAt(week - TimeSpan.FromSeconds(1)));
        Assert.True(waiting.IsExpiredAt(week));
        Assert.False(active.IsExpiredAt(week + TimeSpan.FromDays(30)));
        Assert.False(adding.IsExpiredAt(week + TimeSpan.FromDays(30)));
    }
}
