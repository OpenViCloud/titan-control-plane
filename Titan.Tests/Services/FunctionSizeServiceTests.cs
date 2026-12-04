using Microsoft.Extensions.Logging;
using Moq;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Catalog.FunctionSize;
using Titan.Application.Commands.Catalog.FunctionSize.Contracts;
using Titan.Application.Queries.Catalog.FunctionSize;
using Titan.Application.Queries.Catalog.FunctionSize.Contracts;
using Titan.Domain.Aggregates.AdminAuditLog;
using Titan.Domain.Aggregates.FunctionSize;
using Titan.Domain.Exceptions;
using Titan.Domain.Repositories;
using Titan.Tests.Fakes;

namespace Titan.Tests.Services;

// The sizes a function takes and their prices (titan-ops features/ovc-function/design.md#function-billing).
public class FunctionSizeServiceTests
{
    private const string Actor = "kc-admin-1";

    [Fact]
    public async Task List_IsSmallestFirst_WithTheCpuThatGoesWithTheMemory_AndThePriceAnHour()
    {
        var (_, repo, _) = Build(Size(2048, 187m), Size(256, 28m), Size(512, 60m));

        List<FunctionSizeQueryResult> list = await new ListFunctionSizesQueryHandler(repo).HandleAsync(new ListFunctionSizesQuery());

        Assert.Equal(new[] { 256, 512, 2048 }, list.Select(s => s.MemoryMiB).ToArray());
        Assert.Equal(new[] { 250, 500, 2000 }, list.Select(s => s.CpuMillicores).ToArray());
        Assert.Equal(new[] { 28m, 60m, 187m }, list.Select(s => s.PricePerHour).ToArray());
    }

    [Fact]
    public async Task UpdatePrice_ReplacesThePrice_AndRecordsWhoChangedWhichSizeFromWhatToWhat_InOneSave()
    {
        var (handler, repo, audit) = Build(Size(256, 39m));

        await handler.HandleAsync(new UpdateFunctionSizePriceCommand(256, 45m));

        Assert.Equal(45m, repo.Sizes.Single().PricePerHour.PerUnit);
        AdminAuditLog entry = Assert.Single(audit.Staged);
        Assert.Equal(UpdateFunctionSizePriceCommandHandler.PriceChangeAction, entry.Action);
        Assert.Equal("function_size", entry.ResourceType);
        Assert.Equal(Actor, entry.ActorKeycloakUserId);
        Assert.Equal("256", entry.ResourceKey);
        Assert.Equal("39 -> 45", entry.Detail);
        Assert.Equal(Guid.Empty, entry.OwnerTenantId);
        Assert.Equal(1, repo.SaveCount);
    }

    [Theory]
    [InlineData(384)]
    [InlineData(128)]    // the size dropped from the catalog: its row is gone, so there is no price to change
    public async Task UpdatePrice_OfASizeThatDoesNotExist_IsNotFound_AndRecordsNothing(int memoryMiB)
    {
        var (handler, repo, audit) = Build(Size(256, 39m));

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => handler.HandleAsync(new UpdateFunctionSizePriceCommand(memoryMiB, 45m)));

        Assert.Equal("FUNCTION_SIZE_NOT_FOUND", ex.Code);
        Assert.Empty(audit.Staged);
        Assert.Equal(0, repo.SaveCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task UpdatePrice_ToZeroOrLess_LeavesTheSizeAndRecordsNothing(decimal price)
    {
        var (handler, repo, audit) = Build(Size(256, 39m));

        await Assert.ThrowsAsync<ArgumentException>(() => handler.HandleAsync(new UpdateFunctionSizePriceCommand(256, price)));

        Assert.Equal(39m, repo.Sizes.Single().PricePerHour.PerUnit);
        Assert.Empty(audit.Staged);
        Assert.Equal(0, repo.SaveCount);
    }

    private static FunctionSize Size(int memoryMiB, decimal price) => FunctionSize.Create(memoryMiB, price);

    private static (UpdateFunctionSizePriceCommandHandler Handler, StubRepo Repo, FakeAdminAuditLogRepository Audit) Build(params FunctionSize[] seed)
    {
        var repo = new StubRepo(seed);
        var audit = new FakeAdminAuditLogRepository();
        var currentUser = new Mock<ICurrentUser>();
        currentUser.Setup(u => u.KeycloakUserId).Returns(Actor);
        return (new UpdateFunctionSizePriceCommandHandler(repo, audit, currentUser.Object,
            Mock.Of<ILogger<UpdateFunctionSizePriceCommandHandler>>()), repo, audit);
    }

    private sealed class StubRepo(params FunctionSize[] seed) : IFunctionSizeRepository
    {
        public List<FunctionSize> Sizes { get; } = seed.ToList();
        public int SaveCount { get; private set; }

        public Task<FunctionSize?> FindByMemoryAsync(int memoryMiB, CancellationToken ct = default) =>
            Task.FromResult(Sizes.FirstOrDefault(s => s.MemoryMiB == memoryMiB));

        public Task<List<FunctionSize>> ListAllAsync(CancellationToken ct = default) => Task.FromResult(Sizes.ToList());

        public Task SaveAsync(CancellationToken ct = default)
        {
            SaveCount++;
            return Task.CompletedTask;
        }
    }
}
