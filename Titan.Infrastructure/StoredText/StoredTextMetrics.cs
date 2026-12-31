using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Prometheus;
using Titan.Infrastructure.Persistence;

namespace Titan.Infrastructure.StoredText;

/// The open findings as gauges, read from the database at each scrape, so every pod answers the same whichever one ran the
/// pass (titan-ops architecture/background-jobs.md#stored-text-scan).
public sealed class StoredTextMetrics(IServiceScopeFactory scopes, ILogger<StoredTextMetrics> logger)
{
    /// One series, so one line of an alert, per finding; the total counts the rest.
    public const int MaxSeries = 20;

    private static readonly Gauge Open = Metrics.CreateGauge(
        "titan_stored_text_findings_open", "Stored values that look like an attack and that nobody has accepted.");

    private static readonly Gauge Finding = Metrics.CreateGauge(
        "titan_stored_text_finding", "One open finding, the newest first up to a ceiling.",
        new GaugeConfiguration { LabelNames = ["finding", "table", "column", "row", "kind"], SuppressInitialValue = true });

    private readonly SemaphoreSlim _turn = new(1, 1);

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            IQueryable<StoredTextFinding> open = scope.ServiceProvider.GetRequiredService<TitanDbContext>()
                .StoredTextFindings.AsNoTracking().Where(f => f.AcceptedAt == null);
            int count = await open.CountAsync(deadline.Token);
            List<StoredTextFinding> newest = await open
                .OrderByDescending(f => f.FirstSeenAt).ThenBy(f => f.Id).Take(MaxSeries).ToListAsync(deadline.Token);
            Show(count, newest);
        }
        catch (ObjectDisposedException)
        {
            // The registry outlives a host that has stopped.
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Without the database the other metrics must still be served, and the last known findings stand.
            logger.LogWarning(e, "The stored text findings could not be read for the metrics");
        }
        finally
        {
            _turn.Release();
        }
    }

    private static void Show(int count, List<StoredTextFinding> newest)
    {
        Open.Set(count);
        List<string[]> labels = newest.Select(f => new[] { f.Id.ToString(), f.TableName, f.ColumnName, f.RowKey, f.Kind }).ToList();
        foreach (string[] gone in Finding.GetAllLabelValues().Where(old => !labels.Any(l => l.SequenceEqual(old))).ToList())
        {
            Finding.RemoveLabelled(gone);
        }
        foreach (string[] label in labels)
        {
            Finding.WithLabels(label).Set(1);
        }
    }
}
