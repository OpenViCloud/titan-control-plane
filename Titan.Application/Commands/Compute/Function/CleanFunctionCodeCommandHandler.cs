using Microsoft.Extensions.Logging;
using Titan.Application.Abstractions;
using Titan.Application.Commands.Compute.Function.Contracts;
using Titan.Domain.Aggregates.Function;
using Titan.Domain.Repositories;
using FunctionAggregate = Titan.Domain.Aggregates.Function.Function;

namespace Titan.Application.Commands.Compute.Function;

// The function-code-cleanup job (titan-ops features/ovc-function/design.md#code-storage): the zip and the image of every
// discarded version, and of every version of a deleted function, then the version's row. A version's zip is its own; its
// image is not necessarily: the registry names an image by its content, so versions made from one zip on one runtime are
// one image, and it stays while a kept version is on it (Function.HasKeptVersionOnImageOf; an upload of the same code that
// lands after the function was loaded and before the delete is a race accepted, titan-ops
// features/ovc-function/design.md#debts). The two deletes run outside any lock and are idempotent; the row goes last,
// under the function's lock, so a version whose zip or image could not be deleted keeps its row and the next pass tries
// again. One version's failure does not stop the others.
// Then the code no version row names: an upload that failed between its zip and its row left the zip, and the image if it
// got that far (titan-ops features/ovc-function/design.md#code-storage). The zip is written first and goes last, so the
// zip says what is left to remove. Only after OrphanAge, far past the longest upload, and only when it cannot be the
// code of a version the cluster runs, whose row was lost with a database brought back from an older backup: the function
// must be known, as no row of a function is ever removed, and have moved on since (Function.HasMovedOnFromCodeOf).
public class CleanFunctionCodeCommandHandler(
    IFunctionRepository repo,
    IFunctionCodeStore codeStore,
    IFunctionImageRegistry registry,
    TimeProvider clock,
    ILogger<CleanFunctionCodeCommandHandler> logger)
{
    public const string Job = "function-code-cleanup";
    public static readonly TimeSpan OrphanAge = TimeSpan.FromHours(24);

    public async Task HandleAsync(CleanFunctionCodeCommand command, CancellationToken ct = default)
    {
        int cleaned = 0, failed = 0;
        foreach (FunctionAggregate function in await repo.ListWithCodeToCleanAsync(ct))
        {
            foreach (FunctionVersion version in function.VersionsToClean.ToList())
            {
                try
                {
                    await codeStore.DeleteAsync(version.CodeKey, ct);
                    if (!function.HasKeptVersionOnImageOf(version))
                    {
                        await registry.DeleteFunctionImageAsync(function.TenantId, function.Id, version.ImageDigest, ct);
                    }
                }
                catch (FunctionArtifactException e)
                {
                    failed++;
                    logger.LogWarning("Function code cleanup: version {VersionId} of function {FunctionId} kept for the next pass: {Error}",
                        version.Id, function.Id, e.Message);
                    continue;
                }

                FunctionAggregate? locked = await repo.FindByIdForUpdateAsync(function.Id, ct);
                locked?.ForgetCode(version.Id);
                await repo.SaveAsync(ct);
                cleaned++;
            }
        }
        logger.LogInformation("Function code cleanup: {Cleaned} versions removed, {Failed} kept for the next pass", cleaned, failed);
        await CleanOrphansAsync(ct);
    }

    private async Task CleanOrphansAsync(CancellationToken ct)
    {
        List<(FunctionCodeKey Key, DateTimeOffset WrittenAt)> orphans;
        try
        {
            orphans = await ListOrphansAsync(ct);
        }
        catch (FunctionArtifactException e)
        {
            logger.LogWarning("Function code cleanup: the code of failed uploads was not looked for: {Error}", e.Message);
            return;
        }

        int removed = 0, failed = 0;
        foreach ((FunctionCodeKey orphan, DateTimeOffset writtenAt) in orphans)
        {
            FunctionAggregate? function = await repo.FindByIdAsync(orphan.FunctionId, ct);
            if (function == null || function.TenantId != orphan.TenantId)
            {
                logger.LogWarning("Function code cleanup: the zip of version {VersionId} is left: Titan does not know function {FunctionId}",
                    orphan.VersionId, orphan.FunctionId);
                continue;
            }
            if (!function.HasMovedOnFromCodeOf(writtenAt))
            {
                continue;
            }
            try
            {
                string? digest = await registry.FindFunctionImageAsync(orphan.TenantId, orphan.FunctionId, orphan.VersionId, ct);
                // Every version with a row counts, the discarded ones too: their own pass removes their image.
                bool isShared = function.Versions.Any(v => v.ImageDigest == digest);
                if (digest != null && !isShared)
                {
                    await registry.DeleteFunctionImageAsync(orphan.TenantId, orphan.FunctionId, digest, ct);
                }
                await codeStore.DeleteAsync(FunctionAggregate.CodeKeyFor(orphan.TenantId, orphan.FunctionId, orphan.VersionId), ct);
                removed++;
            }
            catch (FunctionArtifactException e)
            {
                failed++;
                logger.LogWarning("Function code cleanup: the code of failed upload {VersionId} of function {FunctionId} kept for the next pass: {Error}",
                    orphan.VersionId, orphan.FunctionId, e.Message);
            }
        }
        if (removed + failed > 0)
        {
            logger.LogInformation("Function code cleanup: the code of {Removed} failed uploads removed, {Failed} kept for the next pass", removed, failed);
        }
    }

    private async Task<List<(FunctionCodeKey Key, DateTimeOffset WrittenAt)>> ListOrphansAsync(CancellationToken ct)
    {
        DateTimeOffset writtenBefore = clock.GetUtcNow() - OrphanAge;
        var old = new List<(FunctionCodeKey Key, DateTimeOffset WrittenAt)>();
        foreach (FunctionCodeObject stored in await codeStore.ListAsync(FunctionAggregate.CodeKeyPrefix, ct))
        {
            FunctionCodeKey? key = FunctionAggregate.ReadCodeKey(stored.Key);
            if (key != null && stored.LastModified < writtenBefore)
            {
                old.Add((key, stored.LastModified));
            }
        }
        if (old.Count == 0)
        {
            return old;
        }
        HashSet<Guid> withARow = await repo.FindVersionsWithARowAsync(old.Select(o => o.Key.VersionId).ToList(), ct);
        return old.Where(o => !withARow.Contains(o.Key.VersionId)).ToList();
    }
}
