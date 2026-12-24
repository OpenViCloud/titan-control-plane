using Microsoft.EntityFrameworkCore;
using Npgsql;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Aggregates.ProviderCommand;
using Titan.Infrastructure.Endpoints;
using Titan.Infrastructure.Persistence;
using Titan.Infrastructure.ProviderCommands;
using Titan.Infrastructure.Repositories;

namespace Titan.Tests.Infrastructure.Integration;

/// What only Postgres can show of a function's custom hostnames (titan-ops features/ovc-function/design.md#function-custom-domain):
/// the unique index that keeps one name on one function over every tenant until it is Deleted, and agrees with
/// FunctionRepository.HostnameIsHeldAsync; two tenants adding one name at once; two adds of one tenant at once against its
/// quota, on the tenant's lock; the expiry job's read; and the stuck-request view joining a waiting hostname to its command
/// row (titan-ops architecture/resource-lifecycle.md#lost-and-stale).
/// Category=Integration — its own CI step.
[Trait("Category", "Integration")]
[Collection(PostgresCollection.Name)]
public class FunctionHostnameDbTests(PostgresFixture pg)
{
    // A name of its own per test: the database is shared by the collection.
    private readonly string _name = $"h{Guid.NewGuid():N}"[..16] + ".example.com";

    private async Task<Function> StoredRunningFunctionAsync(Guid tenant)
    {
        Function function = TestFunctions.AFunction(tenant, name: $"fn-{Guid.NewGuid():N}"[..12]);
        function.Running();
        await using TitanDbContext db = pg.NewDbContext();
        db.Functions.Add(function);
        await db.SaveChangesAsync();
        return function;
    }

    private async Task<Guid> AddThroughTheHandlerAsync(Function function, string name)
    {
        await using TitanDbContext db = pg.NewDbContext();
        var handler = new AddFunctionHostnameCommandHandler(new FunctionRepository(db), Callers.TenantMember(function.TenantId),
            new ProviderCommandQueue(new ProviderCommandRepository(db), TimeProvider.System));
        return (await handler.HandleAsync(new AddFunctionHostnameCommand(function.Id, name))).HostnameId;
    }

    private async Task<bool> HeldAsync(string name)
    {
        await using TitanDbContext db = pg.NewDbContext();
        return await new FunctionRepository(db).HostnameIsHeldAsync(CustomHostname.Parse(name));
    }

    private async Task<FunctionHostname> HostnameAsync(Guid functionId, Guid hostnameId)
    {
        await using TitanDbContext db = pg.NewDbContext();
        Function function = await new FunctionRepository(db).FindByIdAsync(functionId) ?? throw new InvalidOperationException("gone");
        return function.Hostnames.Single(h => h.Id == hostnameId);
    }

    // The worker's Done of the create, with the state it saw, through the real repository and its lock.
    private async Task ReportCreateDoneAsync(Guid functionId, Guid hostnameId, FunctionHostnameStatus state)
    {
        await using TitanDbContext db = pg.NewDbContext();
        Function function = await new FunctionRepository(db).FindByIdForUpdateAsync(functionId) ?? throw new InvalidOperationException("gone");
        Guid operationId = function.Hostnames.Single(h => h.Id == hostnameId).Operation.PendingId!.Value;
        function.HostnameCreateSucceeded(hostnameId, operationId, state);
        await db.SaveChangesAsync();
    }

    private async Task AddedDaysAgoAsync(Guid hostnameId, int days)
    {
        await using TitanDbContext db = pg.NewDbContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE core.function_hostnames SET created_at = now() - make_interval(days => {days}) WHERE id = {hostnameId}");
    }

    private async Task AskedMinutesAgoAsync(Guid hostnameId, int minutes)
    {
        await using TitanDbContext db = pg.NewDbContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE core.function_hostnames SET pending_request_asked_at = now() - make_interval(mins => {minutes}) WHERE id = {hostnameId}");
    }

    // The handler's read lets the second add through when it bypasses it; the index refuses the row.
    [Fact]
    public async Task ANameOnAFunction_IsRefusedByTheIndex_OnAFunctionOfAnotherTenant()
    {
        Function first = await StoredRunningFunctionAsync(Guid.NewGuid());
        Function other = await StoredRunningFunctionAsync(Guid.NewGuid());
        await AddThroughTheHandlerAsync(first, _name);

        await using TitanDbContext db = pg.NewDbContext();
        Function tracked = await new FunctionRepository(db).FindByIdForUpdateAsync(other.Id) ?? throw new InvalidOperationException("gone");
        tracked.AddHostname(Guid.NewGuid(), CustomHostname.Parse(_name));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        PostgresException clash = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal((PostgresErrorCodes.UniqueViolation, FunctionHostnameConfiguration.HostnameIndexName),
            (clash.SqlState, clash.ConstraintName));
        Assert.Equal((409, ErrorStatus.FunctionHostnameTakenCode), (ErrorStatus.For(ex).Status, ErrorStatus.For(ex).Code));
    }

    // Two tenants hold no lock in common: both may pass the read, and the index lets one commit. Either way the other is
    // answered 409 FUNCTION_HOSTNAME_TAKEN, and one row holds the name.
    [Fact]
    public async Task TwoTenants_AddingOneName_AtOnce_OneHoldsIt_AndTheOtherIs409Taken()
    {
        Function first = await StoredRunningFunctionAsync(Guid.NewGuid());
        Function second = await StoredRunningFunctionAsync(Guid.NewGuid());

        Task<Guid>[] adds = [AddThroughTheHandlerAsync(first, _name), AddThroughTheHandlerAsync(second, _name)];
        try
        {
            await Task.WhenAll(adds);
        }
        catch
        {
            // Read each task below.
        }

        Assert.Equal(1, adds.Count(t => t.IsCompletedSuccessfully));
        Task<Guid> lost = Assert.Single(adds, t => t.IsFaulted);
        ErrorStatus answer = ErrorStatus.For(lost.Exception!.InnerException);
        Assert.Equal((409, ErrorStatus.FunctionHostnameTakenCode), (answer.Status, answer.Code));
        CustomHostname name = CustomHostname.Parse(_name);
        await using TitanDbContext db = pg.NewDbContext();
        Assert.Equal(1, await db.FunctionHostnames.CountAsync(h => h.Hostname == name));
    }

    // The quota spans the tenant: two adds at once on two of its functions take turns on the tenant's lock, so with four
    // held one passes and the other is answered FUNCTION_HOSTNAME_QUOTA_EXCEEDED.
    [Fact]
    public async Task TwoAdds_AtOnce_OnTwoFunctionsOfATenantWithFourHostnames_LetOneThrough()
    {
        Guid tenant = Guid.NewGuid();
        Function first = await StoredRunningFunctionAsync(tenant);
        Function second = await StoredRunningFunctionAsync(tenant);
        for (int i = 0; i < Function.MaxHostnamesPerTenant - 1; i++)
        {
            await AddThroughTheHandlerAsync(first, $"{i}{_name}");
        }

        Task<Guid>[] adds = [AddThroughTheHandlerAsync(first, $"a{_name}"), AddThroughTheHandlerAsync(second, $"b{_name}")];
        try
        {
            await Task.WhenAll(adds);
        }
        catch
        {
            // Read each task below.
        }

        Assert.Equal(1, adds.Count(t => t.IsCompletedSuccessfully));
        Task<Guid> refused = Assert.Single(adds, t => t.IsFaulted);
        Assert.Equal("FUNCTION_HOSTNAME_QUOTA_EXCEEDED", ErrorStatus.For(refused.Exception!.InnerException).Code);
        await using TitanDbContext db = pg.NewDbContext();
        Assert.Equal(Function.MaxHostnamesPerTenant,
            await db.FunctionHostnames.CountAsync(h => h.FunctionId == first.Id || h.FunctionId == second.Id));
    }

    // The worker's Done of the delete makes the hostname Deleted: the read and the index both let the name go.
    [Fact]
    public async Task TheNameOfADeletedHostname_IsFree_ForTheReadAndTheIndex()
    {
        Function first = await StoredRunningFunctionAsync(Guid.NewGuid());
        Function other = await StoredRunningFunctionAsync(Guid.NewGuid());
        Guid hostnameId = await AddThroughTheHandlerAsync(first, _name);
        await ReportCreateDoneAsync(first.Id, hostnameId, FunctionHostnameStatus.WaitingForDns);
        await using (TitanDbContext db = pg.NewDbContext())
        {
            Function tracked = await new FunctionRepository(db).FindByIdForUpdateAsync(first.Id) ?? throw new InvalidOperationException("gone");
            Guid operationId = tracked.DeleteHostname(hostnameId);
            tracked.HostnameDeleteSucceeded(hostnameId, operationId);
            await db.SaveChangesAsync();
        }
        bool heldBefore = await HeldAsync(_name);

        Guid again = await AddThroughTheHandlerAsync(other, _name);

        Assert.False(heldBefore);
        Assert.True(await HeldAsync(_name));
        Assert.Equal(FunctionHostnameStatus.Creating, (await HostnameAsync(other.Id, again)).Status);
    }

    // The job's SQL read and the domain's IsExpiredAt agree: of two hostnames added eight days ago, the one never Active
    // is deleted with its command row, the one Active once is left, and a second run deletes nothing more.
    [Fact]
    public async Task TheExpiryJob_DeletesTheHostnameNeverActive_AndLeavesTheOneActiveOnce()
    {
        Function function = await StoredRunningFunctionAsync(Guid.NewGuid());
        Guid waiting = await AddThroughTheHandlerAsync(function, _name);
        Guid active = await AddThroughTheHandlerAsync(function, "www." + _name);
        await ReportCreateDoneAsync(function.Id, waiting, FunctionHostnameStatus.WaitingForDns);
        await ReportCreateDoneAsync(function.Id, active, FunctionHostnameStatus.Active);
        await AddedDaysAgoAsync(waiting, 8);
        await AddedDaysAgoAsync(active, 8);

        int firstRun = await ExpireThroughTheHandlerAsync();
        int secondRun = await ExpireThroughTheHandlerAsync();

        Assert.Equal((1, 0), (firstRun, secondRun));
        FunctionHostname expired = await HostnameAsync(function.Id, waiting);
        Assert.Equal(FunctionHostnameStatus.Deleting, expired.Status);
        Assert.Equal(FunctionHostnameStatus.Active, (await HostnameAsync(function.Id, active)).Status);
        await using TitanDbContext db = pg.NewDbContext();
        ProviderCommand delete = await db.ProviderCommands.AsNoTracking()
            .SingleAsync(c => c.Kind == ProviderCommandKinds.FunctionHostnameDelete && c.ResourceId == function.Id);
        Assert.Equal($"function-hostname-delete-{waiting}-{expired.Operation.PendingId}", delete.Key);
    }

    private async Task<int> ExpireThroughTheHandlerAsync()
    {
        await using TitanDbContext db = pg.NewDbContext();
        var handler = new ExpireFunctionHostnamesCommandHandler(new FunctionRepository(db),
            new ProviderCommandQueue(new ProviderCommandRepository(db), TimeProvider.System), TimeProvider.System);
        return await handler.HandleAsync(new ExpireFunctionHostnamesCommand());
    }

    // An add whose command never reports, listed once it is older than the threshold, joined to its command row by the key.
    [Fact]
    public async Task AStuckAdd_IsListed_WithItsTenant_AndItsCommandRowsStatus()
    {
        Function function = await StoredRunningFunctionAsync(Guid.NewGuid());
        Guid hostnameId = await AddThroughTheHandlerAsync(function, _name);
        await AskedMinutesAgoAsync(hostnameId, 20);
        Guid requestId = (await HostnameAsync(function.Id, hostnameId)).Operation.PendingId!.Value;

        await using TitanDbContext read = pg.NewDbContext();
        IReadOnlyList<StuckRequest> stuck = await new PendingRequestReader(read).ListStuckAsync(TimeSpan.FromMinutes(15));

        StuckRequest add = Assert.Single(stuck, s => s.Id == hostnameId);
        Assert.Equal(("function-hostname", (Guid?)function.TenantId, requestId, "Create", "Pending"),
            (add.Resource, add.TenantId, add.RequestId, add.Kind, add.CommandStatus));
    }
}
