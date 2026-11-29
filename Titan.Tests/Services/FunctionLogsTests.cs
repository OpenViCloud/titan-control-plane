using Moq;
using Titan.Application.Abstractions;
using Titan.Application.Exceptions;
using Titan.Application.Queries.Compute.Function;
using Titan.Application.Queries.Compute.Function.Contracts;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Exceptions;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

// A tenant reads what its function printed (titan-ops features/ovc-function/design.md#function-logs): only its own
// function, never older than the store keeps, newest first.
public class FunctionLogsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 2, 0, 0, TimeSpan.Zero);
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Mock<ICurrentUser> _currentUser = new();
    private readonly Mock<IFunctionLogStore> _store = new();
    private readonly FakeFunctionRepository _repo = new();
    private readonly List<(Guid Tenant, Guid Function, DateTimeOffset Since, int Limit)> _asked = [];

    public FunctionLogsTests()
    {
        _currentUser.Setup(u => u.TenantId).Returns(_tenantId);
        _store.Setup(s => s.ReadAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((Guid t, Guid f, DateTimeOffset since, int limit, CancellationToken _) => _asked.Add((t, f, since, limit)))
            .ReturnsAsync([new FunctionLogLine(Now.AddMinutes(-1), Guid.Empty, "stdout", "hello")]);
    }

    private GetFunctionLogsQueryHandler Handler() => new(_repo, _store.Object, _currentUser.Object, new FixedClock(Now));

    private Function Seed(Guid? tenantId = null)
    {
        Function function = TestFunctions.AFunction(tenantId ?? _tenantId);
        function.Running();
        _repo.Rows.Add(function);
        return function;
    }

    [Fact]
    public async Task Logs_AreReadFromTheFunctionsStream_OfItsTenant()
    {
        Function function = Seed();

        List<FunctionLogLineQueryResult> lines = await Handler().HandleAsync(new GetFunctionLogsQuery(function.Id, Now.AddMinutes(-10), 50));

        Assert.Equal([(_tenantId, function.Id, Now.AddMinutes(-10), 50)], _asked);
        FunctionLogLineQueryResult line = Assert.Single(lines);
        Assert.Equal("hello", line.Message);
        Assert.Equal("stdout", line.Stream);
    }

    [Fact]
    public async Task NoSinceNorLimit_ReadsTheLastHour_AHundredLines()
    {
        Function function = Seed();

        await Handler().HandleAsync(new GetFunctionLogsQuery(function.Id, null, null));

        Assert.Equal([(_tenantId, function.Id, Now.AddHours(-1), 100)], _asked);
    }

    // The store keeps seven days; asked for older, it is asked from seven days ago, so the answer never depends on when
    // the store drops a day.
    [Fact]
    public async Task ASinceOlderThanSevenDays_IsReadFromSevenDaysAgo()
    {
        Function function = Seed();

        await Handler().HandleAsync(new GetFunctionLogsQuery(function.Id, Now.AddDays(-30), 10));

        Assert.Equal(Now.AddDays(-7), _asked.Single().Since);
    }

    [Fact]
    public async Task AnotherTenantsFunction_OrADeletedOne_IsNotFound_AndTheStoreIsNotAsked()
    {
        Function other = Seed(Guid.NewGuid());
        Function deleted = Seed();
        Guid delete = deleted.Delete()!.OperationId;
        deleted.DeleteSucceeded(delete);

        foreach (Guid id in new[] { other.Id, deleted.Id, Guid.NewGuid() })
        {
            var e = await Assert.ThrowsAsync<NotFoundException>(() => Handler().HandleAsync(new GetFunctionLogsQuery(id, null, null)));
            Assert.Equal("FUNCTION_NOT_FOUND", e.Code);
        }
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task AStoreThatFails_Is503_FunctionLogsUnavailable()
    {
        Function function = Seed();
        _store.Setup(s => s.ReadAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FunctionLogStoreException("GET /select/logsql/query: HTTP 401"));

        var e = await Assert.ThrowsAsync<ServiceUnavailableException>(() => Handler().HandleAsync(new GetFunctionLogsQuery(function.Id, null, null)));

        Assert.Equal("FUNCTION_LOGS_UNAVAILABLE", e.Code);
    }
}
