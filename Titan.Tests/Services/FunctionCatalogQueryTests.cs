using Microsoft.Extensions.Time.Testing;
using Titan.Application.Abstractions;
using Titan.Application.Options;
using Titan.Application.Queries.Catalog.FunctionCluster;
using Titan.Application.Queries.Catalog.FunctionCluster.Contracts;
using Titan.Application.Queries.Catalog.FunctionRuntime;
using Titan.Application.Queries.Catalog.FunctionRuntime.Contracts;
using Titan.Domain.Aggregates.FunctionRuntime;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

// What a customer reads before creating a function (titan-ops features/ovc-function/design.md#function-surfaces): the
// function clusters (the form's cluster id) and the runtimes a new version may be packed on (the form's runtime).
public class FunctionCatalogQueryTests
{
    private static FunctionRuntime ARuntime(string name, DateOnly? supportEndsOn) =>
        FunctionRuntime.Create(name, $"ghcr.io/openvicloud/titan-function-runtimes/{name}@sha256:{new string('a', 64)}", "amd64", supportEndsOn);

    [Fact]
    public async Task FunctionClusters_AreTheConfiguredOnes_WithTheirNames_NotTheIncusClusters()
    {
        var options = new FunctionClusterOptions { Clusters = [new FunctionClusterConfig { Id = "fn-dev", Name = "Function dev" }] };

        List<ClusterInfo> list = await new ListFunctionClustersQueryHandler(options).HandleAsync(new ListFunctionClustersQuery());

        Assert.Equal([new ClusterInfo("fn-dev", "Function dev")], list);
    }

    [Fact]
    public async Task FunctionClusters_WithNoneConfigured_AreAnEmptyList()
    {
        List<ClusterInfo> list = await new ListFunctionClustersQueryHandler(new FunctionClusterOptions()).HandleAsync(new ListFunctionClustersQuery());

        Assert.Empty(list);
    }

    [Fact]
    public async Task Runtimes_AreThoseANewVersionMayBePackedOnToday_ByName_WithTheirLastSupportedDay()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2031, 10, 31, 23, 59, 0, TimeSpan.Zero));
        var repo = new FakeFunctionRuntimeRepository(
            ARuntime("python3.15", new DateOnly(2031, 10, 31)),
            ARuntime("go", null),
            ARuntime("nodejs20", new DateOnly(2031, 10, 30)));

        List<FunctionRuntimeQueryResult> list = await new ListFunctionRuntimesQueryHandler(repo, clock).HandleAsync(new ListFunctionRuntimesQuery());

        Assert.Equal(
            [new FunctionRuntimeQueryResult("go", null), new FunctionRuntimeQueryResult("python3.15", new DateOnly(2031, 10, 31))],
            list);
    }

    [Fact]
    public async Task Runtimes_AfterTheLastSupportedDay_LeaveTheList()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2031, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var repo = new FakeFunctionRuntimeRepository(ARuntime("python3.15", new DateOnly(2031, 10, 31)));

        List<FunctionRuntimeQueryResult> list = await new ListFunctionRuntimesQueryHandler(repo, clock).HandleAsync(new ListFunctionRuntimesQuery());

        Assert.Empty(list);
    }
}
