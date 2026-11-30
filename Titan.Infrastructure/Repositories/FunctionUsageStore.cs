using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Titan.Application.Abstractions;
using Titan.Infrastructure.Persistence;

namespace Titan.Infrastructure.Repositories;

// core.function_usage_samples (titan-ops features/ovc-function/design.md#function-billing). The insert is SQL the InMemory provider
// cannot run; FunctionUsageSampleDbTests measures it on Postgres.
public class FunctionUsageStore(TitanDbContext db) : IFunctionUsageStore
{
    // Five parameters a row; Postgres takes at most 65535 parameters in one statement.
    private const int RowsPerStatement = 1000;

    // ON CONFLICT DO NOTHING rather than read-then-insert: two sends of one batch at once still write one row each.
    public async Task AddAsync(IReadOnlyList<FunctionUsageReading> samples, CancellationToken ct = default)
    {
        for (int start = 0; start < samples.Count; start += RowsPerStatement)
        {
            int end = Math.Min(start + RowsPerStatement, samples.Count);
            var sql = new StringBuilder(
                "INSERT INTO core.function_usage_samples (function_id, tenant_id, memory_mib, sampled_at, instances) VALUES ");
            var parameters = new List<NpgsqlParameter>();
            for (int i = start; i < end; i++)
            {
                FunctionUsageReading sample = samples[i];
                if (i > start)
                {
                    sql.Append(", ");
                }
                sql.Append($"(@fn{i}, @tenant{i}, @mem{i}, @at{i}, @n{i})");
                parameters.Add(new NpgsqlParameter($"fn{i}", NpgsqlDbType.Uuid) { Value = sample.FunctionId });
                parameters.Add(new NpgsqlParameter($"tenant{i}", NpgsqlDbType.Uuid) { Value = sample.TenantId });
                parameters.Add(new NpgsqlParameter($"mem{i}", NpgsqlDbType.Integer) { Value = sample.MemoryMiB });
                // Npgsql writes a timestamptz only from a DateTimeOffset at offset zero.
                parameters.Add(new NpgsqlParameter($"at{i}", NpgsqlDbType.TimestampTz) { Value = sample.SampledAt.ToUniversalTime() });
                parameters.Add(new NpgsqlParameter($"n{i}", NpgsqlDbType.Integer) { Value = sample.Instances });
            }
            sql.Append(" ON CONFLICT (function_id, memory_mib, sampled_at) DO NOTHING");
            await db.Database.ExecuteSqlRawAsync(sql.ToString(), parameters, ct);
        }
    }

    public async Task<List<FunctionUsageSum>> SumAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        DateTimeOffset fromUtc = from.ToUniversalTime();
        DateTimeOffset toUtc = to.ToUniversalTime();
        var sums = await db.FunctionUsageSamples
            .AsNoTracking()
            .Where(s => s.SampledAt >= fromUtc && s.SampledAt < toUtc)
            .GroupBy(s => new { s.FunctionId, s.TenantId, s.MemoryMiB })
            .Select(g => new { g.Key.FunctionId, g.Key.TenantId, g.Key.MemoryMiB, Minutes = g.Sum(s => s.Instances) })
            .ToListAsync(ct);

        List<Guid> ids = sums.Select(s => s.FunctionId).Distinct().ToList();
        var names = await db.Functions
            .AsNoTracking()
            .Where(f => ids.Contains(f.Id))
            .Select(f => new { f.Id, f.Name })
            .ToDictionaryAsync(f => f.Id, f => f.Name, ct);

        return sums
            .Select(s => new FunctionUsageSum(
                s.FunctionId, s.TenantId, names.GetValueOrDefault(s.FunctionId), s.MemoryMiB, s.Minutes))
            .ToList();
    }

    public async Task<int> DeleteSampledBeforeAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        DateTimeOffset cutoffUtc = cutoff.ToUniversalTime();
        return await db.FunctionUsageSamples.Where(s => s.SampledAt < cutoffUtc).ExecuteDeleteAsync(ct);
    }
}
