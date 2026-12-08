using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Titan.Infrastructure.Persistence;

namespace Titan.Tests.Infrastructure.Integration;

/// A database with function versions meets the migration that gives a version its cron timeout (titan-ops
/// features/ovc-function/design.md#function-limits): every version there takes its own timeout as the cron timeout, so a
/// deploy again changes nothing for its runs, and the column keeps no default. Down drops the column. The rows before
/// the migration are written in SQL: the model maps the column this schema does not have yet.
/// Category=Integration — its own CI step; needs real Postgres.
[Trait("Category", "Integration")]
public sealed class FunctionCronTimeoutMigrationTests : IAsyncLifetime
{
    private const string MigrationBefore = "20261204080215_FunctionInstances";

    private readonly TestPostgres _container = new();

    public Task InitializeAsync() => _container.StartAsync();
    public async Task DisposeAsync() => await _container.DisposeAsync();

    private TitanDbContext NewDbContext() =>
        new(new DbContextOptionsBuilder<TitanDbContext>().UseNpgsql(_container.GetConnectionString()).Options);

    private async Task MigrateToAsync(string migration)
    {
        await using TitanDbContext db = NewDbContext();
        await db.GetService<IMigrator>().MigrateAsync(migration);
    }

    private async Task MigrateToLatestAsync()
    {
        await using TitanDbContext db = NewDbContext();
        await db.Database.MigrateAsync();
    }

    private async Task SeedAVersionAsync(int timeoutSeconds, string? schedule)
    {
        Guid functionId = Guid.NewGuid(), versionId = Guid.NewGuid();
        await using TitanDbContext db = NewDbContext();
        await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO core.functions (id, tenant_id, cluster_id, name, status, created_at)
VALUES ({functionId}, {Guid.NewGuid()}, 'fn-dev', {"fn-" + functionId.ToString("N")[..8]}, 'Active', now());
INSERT INTO core.function_versions (id, function_id, number, runtime_id, runtime_name, runtime_image, runtime_checks_key, handler,
    memory_mib, timeout_seconds, min_instances, max_instances, code_key, code_sha256, code_bytes, unpacked_bytes, file_count,
    image_digest, image, schedule, created_at)
VALUES ({versionId}, {functionId}, 1, {Guid.NewGuid()}, 'python3.15', 'runtime-image', true, 'main.handler',
    256, {timeoutSeconds}, 0, 10, 'functions/code.zip', 'sha256:c', 1, 1, 1,
    'sha256:d', 'registry/fn@sha256:d', {schedule}, now())");
    }

    private async Task<List<string>> CronTimeoutColumnAsync()
    {
        await using TitanDbContext db = NewDbContext();
        return await db.Database.SqlQueryRaw<string>(
            "SELECT column_name || '=' || coalesce(column_default, 'none') AS \"Value\" FROM information_schema.columns WHERE table_schema = 'core' AND table_name = 'function_versions' AND column_name = 'cron_timeout_seconds'")
            .ToListAsync();
    }

    [Fact]
    public async Task EveryVersionThere_TakesItsOwnTimeoutAsTheCronTimeout_WithOrWithoutASchedule()
    {
        await MigrateToAsync(MigrationBefore);
        await SeedAVersionAsync(timeoutSeconds: 240, schedule: "*/5 * * * *");
        await SeedAVersionAsync(timeoutSeconds: 45, schedule: null);

        await MigrateToLatestAsync();

        await using TitanDbContext db = NewDbContext();
        var rows = await db.Database.SqlQueryRaw<int>(
            "SELECT cron_timeout_seconds AS \"Value\" FROM core.function_versions WHERE timeout_seconds = 240 UNION ALL SELECT cron_timeout_seconds FROM core.function_versions WHERE timeout_seconds = 45")
            .ToListAsync();
        Assert.Equal([240, 45], rows);
    }

    [Fact]
    public async Task TheColumn_KeepsNoDefault()
    {
        await MigrateToLatestAsync();

        Assert.Equal(["cron_timeout_seconds=none"], await CronTimeoutColumnAsync());
    }

    [Fact]
    public async Task Down_DropsTheColumn()
    {
        await MigrateToLatestAsync();
        List<string> after = await CronTimeoutColumnAsync();

        await MigrateToAsync(MigrationBefore);

        Assert.Equal((1, 0), (after.Count, (await CronTimeoutColumnAsync()).Count));
    }
}
