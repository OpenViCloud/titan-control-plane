using Microsoft.EntityFrameworkCore;
using Titan.Domain.Aggregates.Function;
using Titan.Infrastructure.Persistence;
using Titan.Infrastructure.Repositories;

namespace Titan.Tests.Infrastructure;

// Every function query is the SQL twin of a Domain bool (titan-ops architecture/domain-methods.md#plain-code): the tenant
// list and the quota (OccupiesQuota, !IsDeleted), the reconciler's set (IsReconcilable) and the cleanup's
// (VersionsToClean), the names held over every tenant (!FunctionHostname.IsDeleted) and the expiry job's set
// (FunctionHostname.IsExpiredAt). Every shape goes through each query and is compared with the bool. One row per shape.
// The other tests read what a query loads: every read with the versions and the hostnames, FindByIdAsync's function with
// its operation, and the reconciler's set with the versions the Domain reads.
//
// Silent about: Postgres-only behaviour (InMemory runs the same LINQ, not the SQL EF makes of it) and the row lock;
// FunctionRequestsDbTests holds those.
public class FunctionRepositoryStateTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private const string Cluster = TestFunctions.Cluster;

    private static TitanDbContext NewDb() =>
        NewDb($"function-state-{Guid.NewGuid()}");

    // A second context on the same store reads rows back instead of the objects the first one tracks.
    private static TitanDbContext NewDb(string store) =>
        new(new DbContextOptionsBuilder<TitanDbContext>()
            .UseInMemoryDatabase(store)
            .Options);

    private static Dictionary<string, Function> EveryShape()
    {
        Function Make(string name) => TestFunctions.AFunction(Tenant, name: name);

        Function inactive = Make("inactive");
        inactive.WithVersion();
        Function deploying = Make("deploying");
        deploying.Deploy(deploying.WithVersion().Id);
        Function active = Make("active");
        active.Running();
        Function notFound = Make("not-found");
        notFound.Running();
        notFound.MarkNotFound();
        Function deleting = Make("deleting");
        deleting.Running();
        deleting.Delete();
        Function deleted = Make("deleted");
        deleted.Running();
        deleted.DeleteSucceeded(deleted.Delete()!.OperationId);
        Function deletedAtOnce = Make("deleted-at-once");
        deletedAtOnce.WithVersion();
        deletedAtOnce.Delete();
        Function failedButNamed = Make("failed-but-named");
        failedButNamed.DeployFailed(failedButNamed.Deploy(failedButNamed.WithVersion().Id), "fn-made", "not ready", null);
        Function discarding = Make("discarding");
        for (int i = 0; i < Function.KeptVersions + 1; i++) discarding.WithVersion();
        Function otherCluster = TestFunctions.AFunction(Tenant, clusterId: "fn-other", name: "other-cluster");
        otherCluster.Running();

        return new Dictionary<string, Function>
        {
            ["inactive"] = inactive, ["deploying"] = deploying, ["active"] = active, ["not-found"] = notFound,
            ["deleting"] = deleting, ["deleted"] = deleted, ["deleted-at-once"] = deletedAtOnce,
            ["failed-but-named"] = failedButNamed, ["discarding"] = discarding, ["other-cluster"] = otherCluster,
        };
    }

    [Fact]
    public async Task EveryQuery_AgreesWithTheDomainBools_ForEveryShape()
    {
        Dictionary<string, Function> shapes = EveryShape();
        await using TitanDbContext db = NewDb();
        db.Functions.AddRange(shapes.Values);
        await db.SaveChangesAsync();
        var repo = new FunctionRepository(db);

        string[] NamesOf(IEnumerable<Function> functions) => functions.Select(f => f.Name).Order(StringComparer.Ordinal).ToArray();
        string[] Expected(Func<Function, bool> rule) => NamesOf(shapes.Values.Where(rule));

        Assert.Equal(Expected(f => !f.IsDeleted), NamesOf(await repo.ListByTenantAsync(Tenant)));
        Assert.Equal(shapes.Values.Count(f => f.OccupiesQuota), await repo.CountActiveByTenantAsync(Tenant));
        Assert.Equal(Expected(f => f.ClusterId == Cluster && f.IsReconcilable), NamesOf(await repo.ListReconcilableInClusterAsync(Cluster)));
        Assert.Equal(Expected(f => f.VersionsToClean.Any()), NamesOf(await repo.ListWithCodeToCleanAsync()));

        // The shapes say something: each query leaves some out.
        Assert.Equal(["deleted", "deleted-at-once", "discarding"], NamesOf(await repo.ListWithCodeToCleanAsync()));
        Assert.Equal(["active", "deleting", "not-found"], NamesOf(await repo.ListReconcilableInClusterAsync(Cluster)));
        Assert.Equal(8, await repo.CountActiveByTenantAsync(Tenant));
    }

    [Fact]
    public async Task TheStatusesOfAskedFunctions_AreThoseOfTheCluster_AndTheVersionsWithARow_AreThoseThatExist()
    {
        Dictionary<string, Function> shapes = EveryShape();
        await using TitanDbContext db = NewDb();
        db.Functions.AddRange(shapes.Values);
        await db.SaveChangesAsync();
        var repo = new FunctionRepository(db);
        Guid unknown = Guid.NewGuid();

        var statuses = await repo.ReadStatusesInClusterAsync(Cluster,
            [shapes["active"].Id, shapes["deleted"].Id, shapes["other-cluster"].Id, unknown]);
        Guid kept = shapes["active"].Versions.First().Id;
        Guid ofADeleted = shapes["deleted"].Versions.First().Id;

        Assert.Equal(2, statuses.Count);
        Assert.Equal(FunctionStatus.Active, statuses[shapes["active"].Id]);
        Assert.Equal(FunctionStatus.Deleted, statuses[shapes["deleted"].Id]);
        Assert.Equal(new[] { kept, ofADeleted }.Order(), (await repo.FindVersionsWithARowAsync([kept, ofADeleted, unknown])).Order());
    }

    // The reconciler compares the cluster with what a function at rest should hold there: its running version, that
    // version's schedule, and Suspended. A set read without the versions has no desired state, and the reconciler then
    // checks only that the Service exists.
    [Fact]
    public async Task TheReconcilersSet_ComesWithItsVersions_SoAFunctionAtRestHasItsDesiredState()
    {
        Function function = TestFunctions.AFunction(Tenant);
        FunctionVersion version = function.AddVersion(TestFunctions.Spec(function, schedule: "*/5 * * * *"));
        function.Running(version);
        await using TitanDbContext db = NewDb();
        db.Functions.Add(function);
        await db.SaveChangesAsync();

        Function listed = Assert.Single(await new FunctionRepository(db).ListReconcilableInClusterAsync(Cluster));

        Assert.NotSame(function, listed);
        Assert.Equal(new FunctionDesired(version.Id, "*/5 * * * *", false, 0), listed.DesiredOnTheCluster());
    }

    [Fact]
    public async Task AFunction_RoundTrips_WithItsVersions_AndItsOperation()
    {
        Function function = TestFunctions.AFunction(Tenant);
        FunctionVersion version = function.WithVersion(handler: null, memoryMiB: 1024);
        function.Deploy(version.Id);
        await using TitanDbContext db = NewDb();
        db.Functions.Add(function);
        await db.SaveChangesAsync();

        // Untracked: materialised from the store, not handed back from the tracker.
        Function? loaded = await new FunctionRepository(db).FindByIdAsync(function.Id);

        Assert.NotNull(loaded);
        Assert.NotSame(function, loaded);
        Assert.Equal(FunctionStatus.Deploying, loaded.Status);
        Assert.Equal(function.Operation.PendingId, loaded.Operation.PendingId);
        Assert.Equal(version.Id, loaded.DeployingVersionId);
        FunctionVersion loadedVersion = Assert.Single(loaded.Versions);
        Assert.Null(loadedVersion.Handler);
        Assert.Equal(1024, loadedVersion.MemoryMiB);
        Assert.Equal(version.Image, loadedVersion.Image);
    }

    // Every read hands out the whole aggregate: a function read without its versions or its hostnames would answer the
    // Domain from an empty list (a delete that sends no hostname, a count of hostnames that is 0). The function is in
    // every set: running, with a version discarded and a hostname that has waited for its CNAME past the expiry.
    [Fact]
    public async Task EveryRead_LoadsTheVersions_AndTheHostnames()
    {
        Function function = TestFunctions.AFunction(Tenant);
        function.Running();
        for (int i = 0; i < Function.KeptVersions + 1; i++) function.WithVersion();
        Guid hostnameId = Guid.NewGuid();
        Guid add = function.AddHostname(hostnameId, CustomHostname.Parse("api.example.com")).OperationId;
        function.HostnameCreateSucceeded(hostnameId, add, FunctionHostnameStatus.WaitingForDns);
        string store = $"function-reads-{Guid.NewGuid()}";
        await using (TitanDbContext write = NewDb(store))
        {
            write.Functions.Add(function);
            await write.SaveChangesAsync();
        }
        DateTimeOffset pastTheExpiry = DateTimeOffset.UtcNow + Function.HostnamesExpireUnactivatedAfter + TimeSpan.FromDays(1);

        var reads = new Dictionary<string, Func<FunctionRepository, Task<Function?>>>
        {
            ["FindByIdAsync"] = r => r.FindByIdAsync(function.Id),
            ["FindByIdForUpdateAsync"] = r => r.FindByIdForUpdateAsync(function.Id),
            ["ListByTenantAsync"] = async r => (await r.ListByTenantAsync(Tenant)).SingleOrDefault(),
            ["LockByTenantAsync"] = async r => (await r.LockByTenantAsync(Tenant)).SingleOrDefault(),
            ["ListReconcilableInClusterAsync"] = async r => (await r.ListReconcilableInClusterAsync(Cluster)).SingleOrDefault(),
            ["ListWithCodeToCleanAsync"] = async r => (await r.ListWithCodeToCleanAsync()).SingleOrDefault(),
            ["ListWithExpiredHostnamesAsync"] = async r => (await r.ListWithExpiredHostnamesAsync(pastTheExpiry)).SingleOrDefault(),
        };
        // Every method of the repository that hands out a function is here.
        string[] handingOut = typeof(FunctionRepository).GetMethods()
            .Where(m => m.DeclaringType == typeof(FunctionRepository)
                        && (m.ReturnType == typeof(Task<Function?>) || m.ReturnType == typeof(Task<List<Function>>)))
            .Select(m => m.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(handingOut, reads.Keys.Order(StringComparer.Ordinal));

        foreach ((string name, Func<FunctionRepository, Task<Function?>> read) in reads)
        {
            await using TitanDbContext db = NewDb(store);
            Function? loaded = await read(new FunctionRepository(db));
            Assert.True(loaded != null, $"{name} did not hand out the function");
            Assert.True((Function.KeptVersions + 2, 1) == (loaded.Versions.Count, loaded.Hostnames.Count),
                $"{name}: {loaded.Versions.Count} versions, {loaded.Hostnames.Count} hostnames");
        }
    }

    [Fact]
    public async Task TheHostnameQueries_AgreeWithTheDomainBools_ForEveryShape()
    {
        var shapes = new Dictionary<string, Function>();
        Function On(string name)
        {
            Function function = TestFunctions.AFunction(Tenant, name: name);
            function.Running();
            shapes[name] = function;
            return function;
        }
        Guid Add(Function function)
        {
            Guid id = Guid.NewGuid();
            function.AddHostname(id, CustomHostname.Parse($"{function.Name}.example.com"));
            return id;
        }
        Guid Pending(Function function, Guid id) => function.Hostnames.Single(h => h.Id == id).Operation.PendingId!.Value;
        Guid AtRest(string name, FunctionHostnameStatus? state)
        {
            Function function = On(name);
            Guid id = Add(function);
            function.HostnameCreateSucceeded(id, Pending(function, id), state);
            return id;
        }

        Add(On("creating"));
        AtRest("waiting-for-dns", FunctionHostnameStatus.WaitingForDns);
        AtRest("unknown", null);
        AtRest("active", FunctionHostnameStatus.Active);
        Guid once = AtRest("active-once", FunctionHostnameStatus.Active);
        shapes["active-once"].MarkHostnameObserved(once, FunctionHostnameStatus.WaitingForCertificate);
        Function failed = On("failed");
        Guid failedId = Add(failed);
        failed.HostnameCreateFailed(failedId, Pending(failed, failedId), null, "refused", null);
        Guid deleting = AtRest("deleting", FunctionHostnameStatus.WaitingForDns);
        shapes["deleting"].DeleteHostname(deleting);
        Guid deleted = AtRest("deleted", FunctionHostnameStatus.WaitingForDns);
        shapes["deleted"].HostnameDeleteSucceeded(deleted, shapes["deleted"].DeleteHostname(deleted));

        await using TitanDbContext db = NewDb();
        db.Functions.AddRange(shapes.Values);
        await db.SaveChangesAsync();
        var repo = new FunctionRepository(db);
        DateTimeOffset now = DateTimeOffset.UtcNow + Function.HostnamesExpireUnactivatedAfter + TimeSpan.FromDays(1);

        string[] NamesOf(IEnumerable<Function> functions) => functions.Select(f => f.Name).Order(StringComparer.Ordinal).ToArray();
        string[] held = [];
        foreach (Function function in shapes.Values)
        {
            if (await repo.HostnameIsHeldAsync(function.Hostnames.Single().Hostname)) held = [.. held, function.Name];
        }

        Assert.Equal(NamesOf(shapes.Values.Where(f => !f.Hostnames.Single().IsDeleted)), held.Order(StringComparer.Ordinal));
        Assert.Equal(NamesOf(shapes.Values.Where(f => f.Hostnames.Any(h => h.IsExpiredAt(now)))),
            NamesOf(await repo.ListWithExpiredHostnamesAsync(now)));
        // The shapes say something: each query leaves some out.
        Assert.Equal(["failed", "unknown", "waiting-for-dns"], NamesOf(await repo.ListWithExpiredHostnamesAsync(now)));
        Assert.DoesNotContain("deleted", held);
    }
}
